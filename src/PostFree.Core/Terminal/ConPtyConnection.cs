using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PostFree.Core.Terminal;

/// <summary>
/// A Windows pseudo console (ConPTY): two pipes, <c>CreatePseudoConsole</c>, and the shell started into it with
/// <c>PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE</c>. When the shell exits the console is closed, which ends the output pipe.
/// </summary>
[SupportedOSPlatform("windows")]
sealed unsafe partial class ConPtyConnection : ITerminalConnection
{
    const uint ExtendedStartupInfoPresent = 0x00080000, CreateUnicodeEnvironment = 0x00000400, StartfUseStdHandles = 0x00000100;
    static readonly nint PseudoConsoleAttribute = 0x00020016;

    readonly nint _process;
    readonly FileStream _input, _output;
    readonly TaskCompletionSource<int?> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly RegisteredWaitHandle _wait;
    readonly Lock _consoleGate = new(); // Resize (UI thread) vs closing the console (pool)
    nint _console;
    int _disposed;

    ConPtyConnection(nint console, nint process, SafeFileHandle input, SafeFileHandle output)
    {
        (_console, _process) = (console, process);
        _input = new FileStream(input, FileAccess.Write, 0);
        _output = new FileStream(output, FileAccess.Read, 0);
        _wait = ThreadPool.RegisterWaitForSingleObject(new ProcessWait(process), (_, _) => OnExited(), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    public Task<int?> Completion => _exit.Task;

    public static ConPtyConnection Start(ShellProfile profile, string directory, TerminalSize size, IDictionary<string, string> env)
    {
        if (!CreatePipe(out var inputRead, out var inputWrite, 0, 0)) throw Failed("CreatePipe");
        if (!CreatePipe(out var outputRead, out var outputWrite, 0, 0))
        {
            inputRead.Dispose();
            inputWrite.Dispose();
            throw Failed("CreatePipe");
        }
        var hr = CreatePseudoConsole(Coord.Of(size), inputRead, outputWrite, 0, out var console);
        inputRead.Dispose(); // the console holds its own ends
        outputWrite.Dispose();
        if (hr != 0)
        {
            inputWrite.Dispose();
            outputRead.Dispose();
            throw new IOException($"Couldn't create a pseudo console (0x{hr:X8}).");
        }
        nint attributes = 0;
        var initialized = false;
        try
        {
            nint bytes = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
            attributes = Marshal.AllocHGlobal(bytes);
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref bytes)) throw Failed("InitializeProcThreadAttributeList");
            initialized = true;
            if (!UpdateProcThreadAttribute(attributes, 0, PseudoConsoleAttribute, console, IntPtr.Size, 0, 0)) throw Failed("UpdateProcThreadAttribute");
            // No standard handles of ours: without USESTDHANDLES a child of a process with redirected output would write there.
            var startup = new StartupInfoEx { Cb = sizeof(StartupInfoEx), Flags = StartfUseStdHandles, AttributeList = attributes };
            var commandLine = LocalPty.CommandLine(profile.Command, profile.Args) + '\0';
            var block = EnvironmentBlock(env);
            ProcessInformation info;
            fixed (char* cmd = commandLine.ToCharArray(), envBlock = block, dir = directory + '\0')
            {
                if (CreateProcessW(null, cmd, 0, 0, 0, ExtendedStartupInfoPresent | CreateUnicodeEnvironment, envBlock, dir, &startup, &info) == 0)
                    throw Failed($"Starting {profile.Command}");
            }
            CloseHandle(info.Thread);
            return new ConPtyConnection(console, info.Process, inputWrite, outputRead);
        }
        catch
        {
            ClosePseudoConsole(console);
            inputWrite.Dispose();
            outputRead.Dispose();
            throw;
        }
        finally
        {
            if (attributes != 0)
            {
                if (initialized) DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
        }
    }

    static IOException Failed(string what) => new($"{what} failed: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");

    static string EnvironmentBlock(IDictionary<string, string> env)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in env) sb.Append(k).Append('=').Append(v).Append('\0');
        return sb.Append('\0').ToString();
    }

    public int Read(Span<byte> buffer) => _output.Read(buffer);

    public void Write(ReadOnlySpan<byte> data)
    {
        _input.Write(data);
        _input.Flush();
    }

    public void Resize(int columns, int rows)
    {
        lock (_consoleGate)
            if (_console != 0) _ = ResizePseudoConsole(_console, Coord.Of(new TerminalSize(columns, rows)));
    }

    void OnExited()
    {
        _exit.TrySetResult(GetExitCodeProcess(_process, out var code) ? unchecked((int)code) : null);
        // Closing the console ends the output pipe, so the reader sees the end once it has read what is left.
        _ = Task.Run(CloseConsole);
    }

    void CloseConsole()
    {
        nint console;
        lock (_consoleGate) (console, _console) = (_console, 0);
        if (console != 0) ClosePseudoConsole(console); // outside the lock: it can wait for the output to drain
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Off the caller's (UI) thread: closing a console can wait for its output to drain (the session keeps reading it).
        _ = Task.Run(() =>
        {
            using (var unregistered = new ManualResetEvent(false))
            {
                // A running exit callback may still use the process handle: wait for it before closing.
                if (_wait.Unregister(unregistered)) unregistered.WaitOne();
            }
            CloseConsole();
            if (!_exit.Task.IsCompleted) _ = TerminateProcess(_process, 1);
            _exit.TrySetResult(null);
            _input.Dispose();
            _output.Dispose();
            CloseHandle(_process);
        });
    }

    sealed class ProcessWait : WaitHandle
    {
        public ProcessWait(nint process) => SafeWaitHandle = new SafeWaitHandle(process, ownsHandle: false);
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly record struct Coord(short X, short Y)
    {
        public static Coord Of(TerminalSize s) => new((short)Math.Clamp(s.Columns, 1, short.MaxValue), (short)Math.Clamp(s.Rows, 1, short.MaxValue));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfoEx
    {
        public int Cb;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute;
        public uint Flags;
        public short ShowWindow, Reserved2;
        public nint Reserved3, StdInput, StdOutput, StdError;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint attributes, int size);

    [LibraryImport("kernel32.dll")]
    private static partial int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out nint console);

    [LibraryImport("kernel32.dll")]
    private static partial int ResizePseudoConsole(nint console, Coord size);

    [LibraryImport("kernel32.dll")]
    private static partial void ClosePseudoConsole(nint console);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nint size, nint previous, nint returnSize);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateProcessW(string? application, char* commandLine, nint processAttributes, nint threadAttributes, int inheritHandles,
        uint flags, char* environment, char* directory, StartupInfoEx* startup, ProcessInformation* info);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint process, out uint code);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint process, uint code);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
