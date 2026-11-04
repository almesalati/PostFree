using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PostFree.Core.Terminal;

/// <summary>
/// A POSIX pseudo-terminal on macOS and Linux: <c>posix_openpt</c> for the master, the shell started with <c>posix_spawn</c> in a
/// new session (POSIX_SPAWN_SETSID) with the slave opened as its stdin/stdout/stderr, which makes it the controlling terminal,
/// and <c>TIOCSWINSZ</c> for the size. No fork in managed code: the runtime isn't fork-safe.
/// </summary>
// NOTE: built and reviewed on Windows only in this change; the macOS/Linux constants and the arm64 variadic workaround follow
// the platform headers. Run the terminal test on macOS and Linux CI before relying on it there.
[UnsupportedOSPlatform("windows")]
sealed partial class UnixPtyConnection : ITerminalConnection
{
    static readonly bool Mac = OperatingSystem.IsMacOS();
    // Apple arm64 passes variadic arguments on the stack: ioctl / fcntl get six dummy register arguments first.
    static readonly bool AppleArm64 = Mac && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    static readonly int NoCtty = Mac ? 0x20000 : 0x100, CloseOnExecOpen = Mac ? 0 : 0x80000;
    static readonly nuint SetWindowSize = Mac ? 0x80087467 : 0x5414;
    static readonly short SpawnSetSid = (short)(Mac ? 0x400 : 0x80);
    static readonly int SigStop = Mac ? 17 : 19;
    const int ReadWrite = 2, SpawnSetSigDefault = 0x04, SpawnSetSigMask = 0x08, SetFd = 2, CloseOnExec = 1;
    const int EINTR = 4, EIO = 5, SIGHUP = 1, SIGKILL = 9;
    static readonly Lock PtsNameGate = new();

    readonly int _master, _pid;
    readonly TaskCompletionSource<int?> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _disposed;
    long _exitedAt; // Environment.TickCount64 when the shell was reaped, 0 before

    UnixPtyConnection(int master, int pid)
    {
        (_master, _pid) = (master, pid);
        new Thread(WaitForExit) { IsBackground = true, Name = "Terminal process wait" }.Start();
    }

    public Task<int?> Completion => _exit.Task;

    public static unsafe UnixPtyConnection Start(ShellProfile profile, string directory, TerminalSize size, IDictionary<string, string> env)
    {
        var master = posix_openpt(ReadWrite | NoCtty | CloseOnExecOpen);
        if (master < 0) throw Failed("posix_openpt");
        nint fileActions = 0, attributes = 0, argv = 0, envp = 0, sigDefault = 0, sigMask = 0;
        List<nint> strings = [];
        try
        {
            if (Mac) _ = Fcntl(master, SetFd, CloseOnExec);
            if (grantpt(master) != 0 || unlockpt(master) != 0) throw Failed("grantpt");
            string slave;
            lock (PtsNameGate) slave = Marshal.PtrToStringUTF8(ptsname(master)) ?? throw Failed("ptsname");
            SetSize(master, size);

            // Opaque structures: generously sized buffers (glibc's posix_spawnattr_t is 336 bytes, macOS's a pointer).
            fileActions = (nint)NativeMemory.AllocZeroed(1024);
            attributes = (nint)NativeMemory.AllocZeroed(1024);
            sigDefault = (nint)NativeMemory.AllocZeroed(256);
            sigMask = (nint)NativeMemory.AllocZeroed(256);
            Check(posix_spawn_file_actions_init(fileActions), "posix_spawn_file_actions_init");
            Check(posix_spawn_file_actions_addopen(fileActions, 0, slave, ReadWrite, 0), "posix_spawn_file_actions_addopen");
            Check(posix_spawn_file_actions_adddup2(fileActions, 0, 1), "posix_spawn_file_actions_adddup2");
            Check(posix_spawn_file_actions_adddup2(fileActions, 0, 2), "posix_spawn_file_actions_adddup2");
            Check(posix_spawn_file_actions_addclose(fileActions, master), "posix_spawn_file_actions_addclose");
            try { _ = posix_spawn_file_actions_addchdir_np(fileActions, directory); }
            // NOTE: without addchdir_np (glibc before 2.29, macOS before 10.15) the shell starts in the app's directory.
            catch (EntryPointNotFoundException) { }

            Check(posix_spawnattr_init(attributes), "posix_spawnattr_init");
            // Signals the runtime ignores or handles (SIGPIPE ignored, SIGINT, SIGCHLD...) back to their defaults, none blocked.
            _ = sigemptyset(sigDefault);
            for (var sig = 1; sig < 32; sig++)
                if (sig != SIGKILL && sig != SigStop) _ = sigaddset(sigDefault, sig);
            _ = sigemptyset(sigMask);
            Check(posix_spawnattr_setsigdefault(attributes, sigDefault), "posix_spawnattr_setsigdefault");
            Check(posix_spawnattr_setsigmask(attributes, sigMask), "posix_spawnattr_setsigmask");
            Check(posix_spawnattr_setflags(attributes, (short)(SpawnSetSid | SpawnSetSigDefault | SpawnSetSigMask)), "posix_spawnattr_setflags");

            argv = Strings([profile.Command, .. profile.Args], strings);
            envp = Strings([.. env.Select(e => $"{e.Key}={e.Value}")], strings);
            int pid;
            var error = posix_spawnp(&pid, profile.Command, fileActions, attributes, argv, envp);
            if (error != 0) throw new IOException($"Starting {profile.Command} failed: {Marshal.GetPInvokeErrorMessage(error)}");
            return new UnixPtyConnection(master, pid);
        }
        catch
        {
            _ = close(master);
            throw;
        }
        finally
        {
            if (fileActions != 0) _ = posix_spawn_file_actions_destroy(fileActions);
            if (attributes != 0) _ = posix_spawnattr_destroy(attributes);
            foreach (var p in strings) Marshal.FreeCoTaskMem(p);
            foreach (var p in new[] { fileActions, attributes, argv, envp, sigDefault, sigMask })
                if (p != 0) NativeMemory.Free((void*)p);
        }
    }

    /// <summary>A null-terminated array of UTF-8 strings (argv / envp); the strings are added to <paramref name="owned"/> for freeing.</summary>
    static unsafe nint Strings(IReadOnlyList<string> values, List<nint> owned)
    {
        var array = (nint*)NativeMemory.AllocZeroed((nuint)((values.Count + 1) * sizeof(nint)));
        for (var i = 0; i < values.Count; i++)
        {
            var s = Marshal.StringToCoTaskMemUTF8(values[i]);
            owned.Add(s);
            array[i] = s;
        }
        return (nint)array;
    }

    static void Check(int result, string what)
    {
        if (result != 0) throw new IOException($"{what} failed: {Marshal.GetPInvokeErrorMessage(result)}");
    }

    static IOException Failed(string what) => new($"{what} failed: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");

    static unsafe void SetSize(int fd, TerminalSize size)
    {
        var ws = new WinSize { Rows = (ushort)Math.Clamp(size.Rows, 1, ushort.MaxValue), Columns = (ushort)Math.Clamp(size.Columns, 1, ushort.MaxValue) };
        _ = AppleArm64 ? ioctl_variadic(fd, SetWindowSize, 0, 0, 0, 0, 0, 0, &ws) : ioctl(fd, SetWindowSize, &ws);
    }

    static int Fcntl(int fd, int command, int arg) => AppleArm64 ? fcntl_variadic(fd, command, 0, 0, 0, 0, 0, 0, arg) : fcntl(fd, command, arg);

    unsafe void WaitForExit()
    {
        int status;
        while (waitpid(_pid, &status, 0) == -1)
        {
            if (Marshal.GetLastPInvokeError() == EINTR) continue;
            Volatile.Write(ref _exitedAt, Environment.TickCount64);
            _exit.TrySetResult(null); // reaped elsewhere
            return;
        }
        Volatile.Write(ref _exitedAt, Environment.TickCount64);
        // WIFEXITED: the exit status; killed by a signal: 128 + the signal, as shells report it.
        _exit.TrySetResult((status & 0x7F) == 0 ? (status >> 8) & 0xFF : 128 + (status & 0x7F));
    }

    public unsafe int Read(Span<byte> buffer)
    {
        fixed (byte* p = buffer)
        {
            while (true)
            {
                // A background job can keep the slave open after the shell exits, so a plain read would never end: wait in short
                // polls and end the stream a second after the shell was reaped.
                var exitedAt = Volatile.Read(ref _exitedAt);
                if (exitedAt != 0 && Environment.TickCount64 - exitedAt > 1000) return 0;
                var poll = new PollFd { Fd = _master, Events = PollIn };
                var ready = Poll(&poll, 1, 250);
                if (ready == 0) continue;
                if (ready < 0)
                {
                    if (Marshal.GetLastPInvokeError() == EINTR) continue;
                    return 0;
                }
                var n = read(_master, p, buffer.Length);
                if (n >= 0) return (int)n;
                var errno = Marshal.GetLastPInvokeError();
                if (errno == EINTR) continue;
                if (errno == EIO) return 0; // every slave descriptor is closed: the shell has ended
                throw new IOException($"Reading the terminal failed: {Marshal.GetPInvokeErrorMessage(errno)}");
            }
        }
    }

    public unsafe void Write(ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
        {
            var done = 0;
            while (done < data.Length)
            {
                var n = write(_master, p + done, data.Length - done);
                if (n < 0)
                {
                    if (Marshal.GetLastPInvokeError() == EINTR) continue;
                    throw new IOException($"Writing to the terminal failed: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
                }
                done += (int)n;
            }
        }
    }

    public void Resize(int columns, int rows)
    {
        if (Volatile.Read(ref _disposed) == 0) SetSize(_master, new TerminalSize(columns, rows));
    }

    /// <summary>Hangs up the shell's session (SIGHUP, then SIGKILL if it lingers) and closes the master once it has gone.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_exit.Task.IsCompleted) // reaped already: its pid may belong to someone else by now, so no signals
        {
            // After the reader's grace period, so its descriptor can't be reused under a pending read.
            _ = Task.Delay(1500).ContinueWith(_ => close(_master), TaskScheduler.Default);
            return;
        }
        _ = kill(-_pid, SIGHUP);
        _ = Task.Run(async () =>
        {
            if (await Task.WhenAny(_exit.Task, Task.Delay(3000)).ConfigureAwait(false) != _exit.Task && !_exit.Task.IsCompleted) _ = kill(-_pid, SIGKILL);
            await Task.WhenAny(_exit.Task, Task.Delay(1000)).ConfigureAwait(false);
            _ = close(_master); // after the shell is gone, so a blocked read has returned
        });
    }

    const short PollIn = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct PollFd
    {
        public int Fd;
        public short Events, Revents;
    }

    // nfds_t is unsigned long on Linux and unsigned int on macOS; a register-wide argument suits both.
    static unsafe int Poll(PollFd* fds, int count, int timeout) => poll(fds, (nuint)count, timeout);

    [StructLayout(LayoutKind.Sequential)]
    struct WinSize
    {
        public ushort Rows, Columns, XPixels, YPixels;
    }

    [LibraryImport("libc", SetLastError = true)] private static partial int posix_openpt(int flags);
    [LibraryImport("libc", SetLastError = true)] private static partial int grantpt(int fd);
    [LibraryImport("libc", SetLastError = true)] private static partial int unlockpt(int fd);
    [LibraryImport("libc", SetLastError = true)] private static partial nint ptsname(int fd);
    [LibraryImport("libc", SetLastError = true)] private static unsafe partial nint read(int fd, byte* buffer, nint count);
    [LibraryImport("libc", SetLastError = true)] private static unsafe partial nint write(int fd, byte* buffer, nint count);
    [LibraryImport("libc", SetLastError = true)] private static partial int close(int fd);
    [LibraryImport("libc", SetLastError = true)] private static unsafe partial int poll(PollFd* fds, nuint count, int timeout);
    [LibraryImport("libc", SetLastError = true)] private static partial int kill(int pid, int signal);
    [LibraryImport("libc", SetLastError = true)] private static unsafe partial int waitpid(int pid, int* status, int options);
    [LibraryImport("libc", SetLastError = true)] private static unsafe partial int ioctl(int fd, nuint request, WinSize* size);
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static unsafe partial int ioctl_variadic(int fd, nuint request, nint r2, nint r3, nint r4, nint r5, nint r6, nint r7, WinSize* size);
    [LibraryImport("libc", SetLastError = true)] private static partial int fcntl(int fd, int command, int arg);
    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int fcntl_variadic(int fd, int command, nint r2, nint r3, nint r4, nint r5, nint r6, nint r7, int arg);
    [LibraryImport("libc")] private static partial int sigemptyset(nint set);
    [LibraryImport("libc")] private static partial int sigaddset(nint set, int signal);
    [LibraryImport("libc")] private static partial int posix_spawn_file_actions_init(nint actions);
    [LibraryImport("libc")] private static partial int posix_spawn_file_actions_destroy(nint actions);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int posix_spawn_file_actions_addopen(nint actions, int fd, string path, int flags, int mode);
    [LibraryImport("libc")] private static partial int posix_spawn_file_actions_adddup2(nint actions, int fd, int newFd);
    [LibraryImport("libc")] private static partial int posix_spawn_file_actions_addclose(nint actions, int fd);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int posix_spawn_file_actions_addchdir_np(nint actions, string path);
    [LibraryImport("libc")] private static partial int posix_spawnattr_init(nint attributes);
    [LibraryImport("libc")] private static partial int posix_spawnattr_destroy(nint attributes);
    [LibraryImport("libc")] private static partial int posix_spawnattr_setflags(nint attributes, short flags);
    [LibraryImport("libc")] private static partial int posix_spawnattr_setsigdefault(nint attributes, nint set);
    [LibraryImport("libc")] private static partial int posix_spawnattr_setsigmask(nint attributes, nint set);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int posix_spawnp(int* pid, string file, nint actions, nint attributes, nint argv, nint envp);
}
