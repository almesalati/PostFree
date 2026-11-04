namespace PostFree.Core.Terminal;

/// <summary>Grid size in cells.</summary>
public readonly record struct TerminalSize(int Columns, int Rows);

/// <summary>
/// A byte stream to a shell plus its window size: a local pseudo-terminal (<see cref="LocalPty"/>) or a remote shell channel.
/// <see cref="TerminalSession"/> calls <see cref="Read"/> from one dedicated thread and <see cref="Write"/> from one writer at a
/// time, so implementations may block in both.
/// </summary>
public interface ITerminalConnection : IDisposable
{
    /// <summary>Blocks until output arrives and copies it into <paramref name="buffer"/>; 0 once the shell has ended (or the connection closed).</summary>
    int Read(Span<byte> buffer);

    /// <summary>Sends input (keys, paste, terminal replies) to the shell.</summary>
    void Write(ReadOnlySpan<byte> data);

    /// <summary>The terminal's grid changed: tell the other side (TIOCSWINSZ, ResizePseudoConsole, an SSH window-change request).</summary>
    void Resize(int columns, int rows);

    /// <summary>Completes when the shell has ended: its exit code, or null when there is none (a dropped connection).</summary>
    Task<int?> Completion { get; }
}
