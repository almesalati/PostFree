using System.Reflection;
using PostFree.Core.Terminal;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PostFree.Core.Ssh;

/// <summary>
/// An interactive shell on a host: a session channel on the host's pooled connection (<see cref="SshConnections.ConnectAsync"/>, so
/// several terminals share one login and jump hosts work) with a pty request (xterm-256color at the grid size). <see cref="Resize"/>
/// sends a window-change request; the shell's exit status completes <see cref="Completion"/>; a dropped connection completes it
/// with null and <see cref="EndMessage"/> says why.
/// </summary>
public sealed class SshShellConnection : ITerminalConnection
{
    public const string TerminalType = "xterm-256color";

    readonly Stream _stream;
    readonly Action<int, int> _resize;
    readonly Action _close;
    readonly TaskCompletionSource<int?> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Lock _gate = new();
    TerminalSize _size;
    int? _status;
    int _disposed;

    /// <param name="stream">The channel's data: blocking reads, 0 at the end.</param>
    /// <param name="resize">Sends a window-change request (columns, rows).</param>
    /// <param name="close">Closes the channel and releases the connection (called once, on the pool).</param>
    internal SshShellConnection(Stream stream, TerminalSize size, Action<int, int> resize, Action close) =>
        (_stream, _size, _resize, _close) = (stream, size, resize, close);

    /// <summary>The host, for the end message.</summary>
    public string HostName { get; init; } = "the host";

    /// <summary>Why the shell ended without an exit status (the connection dropped, a signal); null while it runs or after a plain exit.</summary>
    public string? EndMessage { get; private set; }

    public Task<int?> Completion => _exit.Task;

    /// <summary>Opens a shell on <paramref name="target"/> at <paramref name="size"/> (on the pool; asks for host keys and prompts through <paramref name="connections"/>).</summary>
    public static Task<SshShellConnection> OpenAsync(SshConnections connections, SshTarget target, TerminalSize size, CancellationToken ct = default) => Task.Run(async () =>
    {
        var lease = await connections.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var client = lease.Client;
            var shell = client.CreateShellStream(TerminalType, (uint)Math.Max(1, size.Columns), (uint)Math.Max(1, size.Rows), 0, 0, 64 * 1024);
            SshShellConnection? connection = null;
            void OnDropped(object? sender, ExceptionEventArgs e) => connection?.Lost(e.Exception);
            connection = new SshShellConnection(shell, size, (c, r) => shell.ChangeWindowSize((uint)c, (uint)r, 0, 0), () =>
            {
                client.ErrorOccurred -= OnDropped;
                try { shell.Dispose(); }
                catch (Exception ex) when (SshConnections.IsConnectError(ex)) { }
                lease.Dispose();
            }) { HostName = target.Name };
            client.ErrorOccurred += OnDropped;
            shell.ErrorOccurred += OnDropped;
            shell.Closed += (_, _) => connection.Ended();
            WatchExitStatus(shell, connection);
            return connection;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }, ct);

    public int Read(Span<byte> buffer)
    {
        try
        {
            var n = _stream.Read(buffer);
            if (n <= 0) EndSoon();
            return n;
        }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException)
        {
            if (_disposed == 0 && ex is not ObjectDisposedException) Lost(ex);
            else EndSoon();
            return 0;
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        try
        {
            _stream.Write(data);
            _stream.Flush();
        }
        catch (SshException ex) { throw new IOException(ex.Message, ex); }
    }

    /// <summary>Sends a window-change request when the size really changed.</summary>
    public void Resize(int columns, int rows)
    {
        lock (_gate)
        {
            if (_size == new TerminalSize(columns, rows) || _exit.Task.IsCompleted) return;
            _size = new(columns, rows);
        }
        try { _resize(columns, rows); }
        catch (Exception ex) when (SshConnections.IsConnectError(ex)) { }
    }

    /// <summary>The server sent the shell's exit status.</summary>
    internal void Exited(int status)
    {
        lock (_gate) _status = status;
    }

    /// <summary>The server reported the shell died of a signal.</summary>
    internal void Signalled(string signal)
    {
        lock (_gate) EndMessage ??= $"The shell on {HostName} was ended by SIG{signal}.";
    }

    /// <summary>The channel ended: completes with the exit status, or null (and why) without one.</summary>
    internal void Ended()
    {
        int? status;
        lock (_gate)
        {
            status = _status;
            if (status is null && _disposed == 0) EndMessage ??= $"The connection to {HostName} closed.";
        }
        _exit.TrySetResult(status);
    }

    /// <summary>
    /// The output ended (EOF). OpenSSH sends the exit status after EOF and before closing the channel, so the end waits for the close
    /// (<see cref="Ended"/>), or <see cref="EndGrace"/> without one.
    /// </summary>
    void EndSoon() => _ = Task.Delay(EndGrace).ContinueWith(_ => Ended(), TaskScheduler.Default);

    static readonly TimeSpan EndGrace = TimeSpan.FromMilliseconds(500);

    /// <summary>The connection dropped: say so, end the read.</summary>
    internal void Lost(Exception ex)
    {
        lock (_gate)
        {
            if (_exit.Task.IsCompleted) return;
            EndMessage = $"The connection to {HostName} was lost: {SshConnections.Describe(ex)}";
        }
        _exit.TrySetResult(null);
        try { _stream.Dispose(); } // unblocks a pending read
        catch (Exception e) when (SshConnections.IsConnectError(e)) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _exit.TrySetResult(null);
        _ = Task.Run(_close); // closing a channel waits for the server's reply: never on the caller's (UI) thread
    }

    // NOTE: ShellStream doesn't expose the exit-status / exit-signal requests; its channel's RequestReceived event does, but the channel
    // and the event's args are internal. They are reached through reflection here; if a later SSH.NET renames them the terminal still
    // works and ends with "The connection closed." instead of the exit code. Upgrade path: a public exit status on ShellStream.
    static readonly FieldInfo? ChannelField = typeof(ShellStream).GetField("_channel", BindingFlags.NonPublic | BindingFlags.Instance);

    static void WatchExitStatus(ShellStream shell, SshShellConnection connection)
    {
        try
        {
            if (ChannelField?.GetValue(shell) is not { } channel || channel.GetType().GetEvent("RequestReceived") is not { EventHandlerType: { } type } ev) return;
            if (type.GetGenericArguments() is not [var args] || args.GetProperty("Info") is not { } info) return;
            var watch = new ExitWatch(connection, info);
            ev.AddEventHandler(channel, Delegate.CreateDelegate(type, watch, typeof(ExitWatch).GetMethod(nameof(ExitWatch.OnRequest))!));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TargetException or MemberAccessException) { }
    }

    sealed class ExitWatch(SshShellConnection connection, PropertyInfo info)
    {
        public void OnRequest(object? sender, EventArgs e)
        {
            // ExitStatusRequestInfo / ExitSignalRequestInfo are internal too: matched by name.
            if (info.GetValue(e) is not { } request) return;
            var type = request.GetType();
            if (type.Name == "ExitStatusRequestInfo" && type.GetProperty("ExitStatus")?.GetValue(request) is uint status) connection.Exited(unchecked((int)status));
            else if (type.Name == "ExitSignalRequestInfo" && type.GetProperty("SignalName")?.GetValue(request) is string signal) connection.Signalled(signal);
        }
    }
}
