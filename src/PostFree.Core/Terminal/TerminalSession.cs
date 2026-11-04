using System.Text;
using System.Threading.Channels;

namespace PostFree.Core.Terminal;

/// <summary>
/// A running terminal: an <see cref="ITerminalConnection"/> read on its own background thread and parsed there into the
/// <see cref="Emulator"/> under <see cref="Sync"/>, so output never touches the UI thread. Input goes through a queue to one writer.
/// A view takes <see cref="Sync"/> to read the screen, and redraws (once per frame) after <see cref="Changed"/>.
/// </summary>
public sealed class TerminalSession : IDisposable
{
    readonly ITerminalConnection _connection;
    readonly Channel<byte[]> _input = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    Thread? _reader;
    volatile bool _disposed;

    public TerminalSession(ITerminalConnection connection, TerminalSize size, int scrollback = 10_000)
    {
        _connection = connection;
        Emulator = new TerminalEmulator(size.Columns, size.Rows, scrollback) { Reply = Send };
    }

    public TerminalEmulator Emulator { get; }

    /// <summary>Held while the emulator parses output; take it to read the screen, the history or the modes.</summary>
    public Lock Sync { get; } = new();

    /// <summary>Output was parsed (raised on the reader thread, once per chunk read).</summary>
    public event Action? Changed;

    /// <summary>The shell ended: its exit code, or null without one. Raised on a background thread, not after <see cref="Dispose"/>.</summary>
    public event Action<int?>? Exited;

    public bool HasExited { get; private set; }

    /// <summary>Output bytes parsed so far (for status and tests).</summary>
    public long BytesRead { get; private set; }

    public void Start()
    {
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "Terminal reader" };
        _reader.Start();
        _ = Task.Run(WriteLoopAsync);
    }

    void ReadLoop()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var n = _connection.Read(buffer);
                if (n <= 0) break;
                if (_disposed) continue; // keep draining: a pseudo console only closes once its output is read
                lock (Sync)
                {
                    Emulator.Feed(buffer.AsSpan(0, n));
                    BytesRead += n;
                }
                Changed?.Invoke();
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { /* the connection closed */ }
        if (_disposed) return;
        int? code = null;
        try
        {
            if (_connection.Completion.Wait(TimeSpan.FromSeconds(5))) code = _connection.Completion.Result;
        }
        catch (AggregateException) { }
        HasExited = true;
        if (!_disposed) Exited?.Invoke(code);
    }

    async Task WriteLoopAsync()
    {
        try
        {
            while (await _input.Reader.WaitToReadAsync().ConfigureAwait(false))
                while (_input.Reader.TryRead(out var data))
                    _connection.Write(data);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { /* the shell is gone; input is dropped */ }
    }

    /// <summary>Queues input (UTF-8); returns at once, any thread.</summary>
    public void Send(string text)
    {
        if (text.Length > 0) Send(Encoding.UTF8.GetBytes(text));
    }

    public void Send(byte[] data)
    {
        if (!_disposed && !HasExited) _input.Writer.TryWrite(data);
    }

    /// <summary>New grid size: the emulator first (under the lock), then the other side.</summary>
    public void Resize(int columns, int rows)
    {
        lock (Sync)
        {
            if (columns == Emulator.Columns && rows == Emulator.Rows) return;
            Emulator.Resize(columns, rows);
        }
        try { _connection.Resize(columns, rows); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _input.Writer.TryComplete();
        _connection.Dispose();
    }
}
