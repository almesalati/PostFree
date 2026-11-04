using System.Text;
using System.Threading.Channels;
using PostFree.Core.Ssh;
using PostFree.Core.Terminal;

namespace PostFree.Core.Tests;

/// <summary>The SSH terminal connection against a fake channel: output, input, window changes, exit status, signals and a dropped connection.</summary>
public sealed class SshShellTests
{
    /// <summary>A channel's data stream: <see cref="Output"/> is what the server sends, <see cref="End"/> its EOF.</summary>
    sealed class FakeChannel : Stream
    {
        readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        byte[]? _pending;
        int _offset;
        public readonly MemoryStream Written = new();
        public bool Disposed { get; private set; }

        public void Output(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
        public void End() => _output.Writer.TryComplete();

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (_pending is null || _offset >= _pending.Length)
            {
                if (!_output.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult() || !_output.Reader.TryRead(out _pending))
                {
                    ObjectDisposedException.ThrowIf(Disposed, this);
                    return 0;
                }
                _offset = 0;
            }
            var n = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsSpan(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => Written.Write(buffer);
        public override void Write(byte[] buffer, int offset, int count) => Written.Write(buffer, offset, count);
        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            _output.Writer.TryComplete();
            base.Dispose(disposing);
        }
    }

    static (SshShellConnection Shell, FakeChannel Channel, List<TerminalSize> Resizes, Func<int> Closes) Open()
    {
        var channel = new FakeChannel();
        List<TerminalSize> resizes = [];
        var closes = 0;
        var shell = new SshShellConnection(channel, new TerminalSize(80, 24), (c, r) => resizes.Add(new(c, r)), () => Interlocked.Increment(ref closes)) { HostName = "web1" };
        return (shell, channel, resizes, () => Volatile.Read(ref closes));
    }

    [Fact]
    public async Task Reads_writes_resizes_and_ends_with_the_exit_status()
    {
        var (shell, channel, resizes, closes) = Open();
        channel.Output("$ ");
        var buffer = new byte[16];
        Assert.Equal("$ ", Encoding.UTF8.GetString(buffer, 0, shell.Read(buffer)));

        shell.Write("ls\r"u8);
        Assert.Equal("ls\r", Encoding.UTF8.GetString(channel.Written.ToArray()));

        shell.Resize(80, 24); // the size it opened with: no request
        shell.Resize(120, 40);
        shell.Resize(120, 40);
        Assert.Equal([new TerminalSize(120, 40)], resizes);

        shell.Exited(3);
        channel.End();
        Assert.Equal(0, shell.Read(buffer));
        Assert.Equal(3, await shell.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Null(shell.EndMessage);
        shell.Resize(100, 30); // ended: nothing more is sent
        Assert.Single(resizes);

        shell.Dispose();
        shell.Dispose();
        await WaitFor(() => closes() == 1);
    }

    [Fact]
    public async Task A_close_without_a_status_or_a_signal_says_why()
    {
        var (shell, channel, _, _) = Open();
        shell.Signalled("KILL");
        channel.End();
        Assert.Equal(0, shell.Read(new byte[8]));
        Assert.Null(await shell.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal("The shell on web1 was ended by SIGKILL.", shell.EndMessage);

        var (plain, plainChannel, _, _) = Open();
        plainChannel.End();
        plain.Ended(); // the channel's Closed event
        Assert.Null(await plain.Completion);
        Assert.Equal("The connection to web1 closed.", plain.EndMessage);
    }

    [Fact]
    public async Task A_dropped_connection_ends_a_blocked_read_with_a_message()
    {
        var (shell, channel, _, _) = Open();
        var reading = Task.Run(() => shell.Read(new byte[8]), TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        shell.Lost(new Renci.SshNet.Common.SshConnectionException("An established connection was aborted."));
        Assert.Equal(0, await reading.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Null(await shell.Completion);
        Assert.StartsWith("The connection to web1 was lost: ", shell.EndMessage);
        Assert.True(channel.Disposed);

        // Through a terminal session, as the tab runs it: the session sees the end and stops.
        var (shell2, channel2, _, _) = Open();
        using var session = new TerminalSession(shell2, new TerminalSize(80, 24));
        var exited = new TaskCompletionSource<int?>();
        session.Exited += code => exited.TrySetResult(code);
        session.Start();
        channel2.Output("hello");
        await WaitFor(() => session.BytesRead == 5);
        shell2.Lost(new IOException("reset"));
        Assert.Null(await exited.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    /// <summary>
    /// Against a real server: <c>PF_SSH_HOST=host:port PF_SSH_USER=u PF_SSH_PASSWORD=p dotnet test --project tests/PostFree.Core.Tests
    /// --filter-class "*SshShellTests" -- --explicit only</c>. Opens two shells on one pooled connection, resizes, and exits with a code.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task Live_shell_over_ssh()
    {
        var hostPort = Environment.GetEnvironmentVariable("PF_SSH_HOST") ?? "127.0.0.1:2222";
        var (host, port) = hostPort.Split(':') is [var h, var p] ? (h, int.Parse(p, System.Globalization.CultureInfo.InvariantCulture)) : (hostPort, 22);
        var target = new SshTarget(Guid.NewGuid(), "live", host, port, Environment.GetEnvironmentVariable("PF_SSH_USER") ?? "test",
            SshAuthKind.Password, null, Environment.GetEnvironmentVariable("PF_SSH_PASSWORD") ?? "test", null, null);
        var root = Path.Combine(Path.GetTempPath(), "pf-shell-" + Guid.NewGuid().ToString("N"));
        using var connections = new SshConnections(KnownHosts.ForWorkspace(root)) { ConfirmHostKey = _ => Task.FromResult(true) };
        var ct = TestContext.Current.CancellationToken;
        using var first = await SshShellConnection.OpenAsync(connections, target, new TerminalSize(100, 30), ct);
        using var second = await SshShellConnection.OpenAsync(connections, target, new TerminalSize(80, 24), ct);
        Assert.Single(connections.Connected);
        first.Resize(132, 43);
        first.Write("stty size; exit 7\n"u8);
        var text = new StringBuilder();
        var buffer = new byte[4096];
        int n;
        while ((n = first.Read(buffer)) > 0) text.Append(Encoding.UTF8.GetString(buffer, 0, n));
        Assert.Contains("43 132", text.ToString());
        Assert.Equal(7, await first.Completion.WaitAsync(TimeSpan.FromSeconds(10), ct));
    }
}
