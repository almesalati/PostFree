using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using PostFree.Core.Terminal;

namespace PostFree.Core.Proxmox;

/// <summary>
/// A terminal over Proxmox's termproxy (<see cref="PveClient.OpenTerminalAsync"/>): the API's <c>vncwebsocket</c> with the
/// <c>binary</c> subprotocol. The client signs in with <c>user:ticket\n</c> and the server answers <c>OK</c>; then input goes as
/// <c>0:&lt;byte length&gt;:&lt;data&gt;</c>, a resize as <c>1:&lt;cols&gt;:&lt;rows&gt;:</c>, a keep-alive <c>2</c> every 30 s,
/// and the output is the raw bytes. Read blocks on its own thread, Write on the writer's; Resize never blocks.
/// </summary>
public sealed class PveTermConnection : ITerminalConnection
{
    static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);
    static readonly byte[] Ping = "2"u8.ToArray();

    readonly WebSocket _ws;
    readonly SemaphoreSlim _send = new(1, 1);
    readonly TaskCompletionSource<int?> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly byte[] _rx = new byte[64 * 1024];
    readonly Timer _ping;
    int _rxStart, _rxEnd, _disposed;
    TerminalSize _size;

    PveTermConnection(WebSocket ws, TerminalSize size)
    {
        (_ws, _size) = (ws, size);
        _ping = new Timer(_ => _ = SendQuietlyAsync(Ping), null, KeepAlive, KeepAlive);
    }

    /// <summary>Signs in on an open termproxy socket, waits for its OK and sends the grid size.</summary>
    internal static async Task<PveTermConnection> StartAsync(WebSocket ws, string user, string ticket, TerminalSize size, CancellationToken ct)
    {
        await ws.SendAsync(Encoding.UTF8.GetBytes($"{user}:{ticket}\n"), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
        var connection = new PveTermConnection(ws, size);
        try
        {
            // The answer is "OK"; output may follow in the same frame.
            var got = 0;
            while (got < 2)
            {
                var r = await ws.ReceiveAsync(connection._rx.AsMemory(got), ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) throw new IOException($"The terminal was refused: {ws.CloseStatusDescription ?? "the server closed it"}.");
                got += r.Count;
            }
            if (connection._rx[0] != 'O' || connection._rx[1] != 'K')
                throw new IOException($"The terminal was refused: {Encoding.UTF8.GetString(connection._rx, 0, Math.Min(got, 200)).Trim()}");
            (connection._rxStart, connection._rxEnd) = (2, got);
            await connection.SendAsync(ResizeFrame(size), ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public Task<int?> Completion => _done.Task;

    public int Read(Span<byte> buffer)
    {
        while (_rxStart == _rxEnd)
        {
            if (_done.Task.IsCompleted) return 0;
            try
            {
                var r = _ws.ReceiveAsync(_rx.AsMemory(), CancellationToken.None).AsTask().GetAwaiter().GetResult();
                if (r.MessageType == WebSocketMessageType.Close) return End();
                (_rxStart, _rxEnd) = (0, r.Count);
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException) { return End(); }
        }
        var n = Math.Min(buffer.Length, _rxEnd - _rxStart);
        _rx.AsSpan(_rxStart, n).CopyTo(buffer);
        _rxStart += n;
        return n;
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        Span<byte> head = stackalloc byte[16];
        var headLength = Encoding.ASCII.GetBytes($"0:{data.Length}:", head);
        var frame = ArrayPool<byte>.Shared.Rent(headLength + data.Length);
        try
        {
            head[..headLength].CopyTo(frame);
            data.CopyTo(frame.AsSpan(headLength));
            try { SendAsync(frame.AsMemory(0, headLength + data.Length), CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { throw new IOException(ex.Message, ex); }
        }
        finally { ArrayPool<byte>.Shared.Return(frame); }
    }

    /// <summary>Sends the new size in the background (called on the UI thread).</summary>
    public void Resize(int columns, int rows)
    {
        if (_size == new TerminalSize(columns, rows) || _done.Task.IsCompleted) return;
        _size = new(columns, rows);
        _ = SendQuietlyAsync(ResizeFrame(_size));
    }

    static byte[] ResizeFrame(TerminalSize size) => Encoding.ASCII.GetBytes($"1:{Math.Max(1, size.Columns)}:{Math.Max(1, size.Rows)}:");

    async Task SendQuietlyAsync(ReadOnlyMemory<byte> frame)
    {
        try { await SendAsync(frame, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or IOException) { End(); }
    }

    /// <summary>One frame at a time (writes, resizes and keep-alives come from different threads).</summary>
    async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (_done.Task.IsCompleted) return;
        await _send.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ws.State == WebSocketState.Open) await _ws.SendAsync(frame, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
        }
        finally { _send.Release(); }
    }

    int End()
    {
        _done.TrySetResult(null);
        return 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ping.Dispose();
        End();
        _ws.Abort(); // unblocks a pending read; termproxy ends the shell when its socket goes
        _ws.Dispose();
    }
}
