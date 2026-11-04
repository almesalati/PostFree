using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PostFree.Core.Ansible;

/// <summary>Whether a runner can run ansible-playbook now, what it found (the version), and how to install it when not.</summary>
public sealed record AnsibleProbe(bool Available, string Summary, string? Help = null);

/// <summary>
/// Where a playbook runs: the control node that executes ansible-playbook. This machine, a WSL distro, and (stubbed until the SSH
/// hosts land) a control host over SSH. A runner runs <see cref="AnsibleCommandLine.Build"/>'s script there with the secrets on
/// its stdin, streams every output line, and on cancel stops the run on the control node, then the local process tree.
/// </summary>
public interface IAnsibleRunner
{
    /// <summary>Stable id for the run tab's picker and local state: "local", "wsl:Ubuntu", "ssh".</summary>
    string Id { get; }
    string Name { get; }
    /// <summary>Is ansible-playbook there (its version), or why not and how to install it. Off the UI thread.</summary>
    Task<AnsibleProbe> ProbeAsync(CancellationToken ct);
    /// <summary>Runs; <paramref name="line"/> gets every output line (any thread). Returns ansible-playbook's exit code (127: not installed).</summary>
    Task<int> RunAsync(AnsibleRunRequest request, Action<string> line, CancellationToken ct);
}

/// <summary>
/// A runner whose control node runs a POSIX shell reached through a local process: this machine's <c>sh</c>, or <c>wsl.exe</c>.
/// Subclasses say how to start the shell with a script and how a local path looks on the control node. The SSH step is one more
/// subclass (ssh with the script as its remote command, the project copied over first).
/// </summary>
public abstract class AnsibleShellRunner : IAnsibleRunner
{
    public abstract string Id { get; }
    public abstract string Name { get; }

    /// <summary>The control node's path for a local path; null when it can't see it (a network share from WSL).</summary>
    public abstract string? MapPath(string localPath);

    /// <summary>A process that runs <paramref name="script"/> in a POSIX shell on the control node, its stdin the script's.</summary>
    protected abstract ProcessStartInfo Shell(string script);

    protected abstract string InstallHelp { get; }

    public virtual async Task<AnsibleProbe> ProbeAsync(CancellationToken ct)
    {
        try
        {
            var (code, output) = await CaptureAsync(Shell("command -v ansible-playbook >/dev/null 2>&1 || exit 127; ansible-playbook --version 2>&1 | head -n 1"),
                TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (code == 127) return new(false, $"ansible-playbook isn't installed on {Name}.", InstallHelp);
            if (code != 0) return new(false, $"{Name}: {FirstLine(output)}", InstallHelp);
            return new(true, FirstLine(output));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or TimeoutException)
        {
            return new(false, $"{Name} can't be started: {ex.Message}", InstallHelp);
        }
    }

    public async Task<int> RunAsync(AnsibleRunRequest request, Action<string> line, CancellationToken ct)
    {
        var (script, stdin) = AnsibleCommandLine.Build(request, p => MapPath(p) ?? throw new InvalidOperationException($"{Name} can't reach {p}: keep the workspace on a local drive."));
        var info = Shell(script);
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = new UTF8Encoding(false);
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        int? pid = null;
        var missing = false;
        void OnLine(string? text)
        {
            if (text is null) return;
            if (text.StartsWith(AnsibleCommandLine.PidMarker, StringComparison.Ordinal))
            {
                if (int.TryParse(text.AsSpan(AnsibleCommandLine.PidMarker.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var p)) pid = p;
                return;
            }
            if (text == AnsibleCommandLine.MissingMarker) { missing = true; return; }
            line(text);
        }
        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.StandardInput.WriteAsync(stdin.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (IOException) { /* the script ended before reading its stdin; its output says why */ }
        try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            await StopAsync(process, pid).ConfigureAwait(false);
            throw;
        }
        process.WaitForExit(); // drains the output events
        if (missing) line($"ansible-playbook isn't installed on {Name}. {InstallHelp}");
        return process.ExitCode;
    }

    /// <summary>Cancel: TERM to the run on the control node (its trap removes the secret files), then the local tree after a grace period.</summary>
    async Task StopAsync(Process process, int? pid)
    {
        if (pid is { } p)
        {
            try
            {
                await CaptureAsync(Shell($"pkill -TERM -P {p.ToString(CultureInfo.InvariantCulture)} 2>/dev/null; kill -TERM {p.ToString(CultureInfo.InvariantCulture)} 2>/dev/null; true"),
                    TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or System.ComponentModel.Win32Exception or IOException or InvalidOperationException or TimeoutException) { }
        }
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Runs a short command and returns its exit code and output (stdout then stderr). UTF-16 output (wsl.exe's own) is decoded too.</summary>
    protected static async Task<(int Code, string Output)> CaptureAsync(ProcessStartInfo info, TimeSpan timeout, CancellationToken ct)
    {
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.RedirectStandardInput = true;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"{info.FileName} didn't start");
        process.StandardInput.Close();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        try
        {
            await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(stdout, cts.Token), process.StandardError.BaseStream.CopyToAsync(stderr, cts.Token),
                process.WaitForExitAsync(cts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw new TimeoutException($"{info.FileName} didn't answer within {timeout.TotalSeconds:0} s");
        }
        return (process.ExitCode, (Decode(stdout.ToArray()) + Decode(stderr.ToArray())).Trim());
    }

    /// <summary>UTF-8, or UTF-16LE when it looks like it (wsl.exe's own messages and lists).</summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        var zeros = 0;
        for (var i = 1; i < bytes.Length; i += 2) if (bytes[i] == 0) zeros++;
        return bytes.Length >= 2 && zeros * 2 >= bytes.Length / 2 ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
    }

    static string FirstLine(string s) => s.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

    /// <summary>The first file named <paramref name="name"/> (with the platform's executable extensions) on PATH.</summary>
    public static string? OnPath(string name)
    {
        string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        foreach (var dir in (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var ext in exts)
            {
                try
                {
                    var file = Path.Combine(dir.Trim('"'), name + ext);
                    if (File.Exists(file)) return file;
                }
                catch (ArgumentException) { /* a malformed PATH entry */ }
            }
        return null;
    }
}

/// <summary>ansible-playbook on this machine (macOS, Linux; on Windows only a Cygwin/MSYS install with sh on PATH).</summary>
// NOTE: on Windows the paths given to sh are C:/… (Cygwin and MSYS accept them); a native Windows Ansible doesn't exist, so WSL is
// the usual choice there.
public sealed class LocalAnsibleRunner : AnsibleShellRunner
{
    public override string Id => "local";
    public override string Name => "this computer";

    public override string? MapPath(string localPath) => OperatingSystem.IsWindows() ? localPath.Replace('\\', '/') : localPath;

    protected override ProcessStartInfo Shell(string script)
    {
        var sh = OperatingSystem.IsWindows() ? OnPath("sh") ?? "sh" : File.Exists("/bin/sh") ? "/bin/sh" : "sh";
        var info = new ProcessStartInfo(sh);
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        return info;
    }

    public override Task<AnsibleProbe> ProbeAsync(CancellationToken ct) =>
        OperatingSystem.IsWindows() && (OnPath("sh") is null || OnPath("ansible-playbook") is null)
            ? Task.FromResult(new AnsibleProbe(false, "Ansible doesn't run on Windows itself.", InstallHelp))
            : base.ProbeAsync(ct);

    protected override string InstallHelp => OperatingSystem.IsWindows()
        ? "Pick a WSL distro instead and install Ansible in it: sudo apt update && sudo apt install -y ansible (or pipx install --include-deps ansible)."
        : OperatingSystem.IsMacOS()
            ? "Install it with Homebrew (brew install ansible) or pipx (pipx install --include-deps ansible), then check again."
            : "Install it with your package manager (sudo apt install ansible, sudo dnf install ansible) or pipx (pipx install --include-deps ansible), then check again.";
}

/// <summary>ansible-playbook inside a WSL distro, the workspace reached through /mnt/&lt;drive&gt;.</summary>
public sealed class WslAnsibleRunner(string distro) : AnsibleShellRunner
{
    public string Distro { get; } = distro;
    public override string Id => "wsl:" + Distro;
    public override string Name => $"WSL ({Distro})";

    public override string? MapPath(string localPath) => AnsibleCommandLine.ToWslPath(localPath);

    /// <summary>
    /// <c>wsl.exe -d distro -e sh -c …</c>: the script travels base64-encoded (a few safe characters, no quoting through the Windows
    /// command line) into a temp file the shell runs, with the script's stdin passed through.
    /// </summary>
    protected override ProcessStartInfo Shell(string script)
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(script));
        var info = new ProcessStartInfo(WslExe);
        foreach (var a in Command(Distro, b64)) info.ArgumentList.Add(a);
        return info;
    }

    /// <summary>wsl.exe's arguments for running a base64-encoded script (tested: no quotes, so nothing for Windows to mangle).</summary>
    public static IReadOnlyList<string> Command(string distro, string base64Script) =>
        ["-d", distro, "-e", "sh", "-c", $"f=$(mktemp) && echo {base64Script} | base64 -d > $f && sh $f; r=$?; rm -f $f; exit $r"];

    static string WslExe => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "wsl.exe");

    protected override string InstallHelp =>
        $"In {Distro}: sudo apt update && sudo apt install -y ansible (or pipx install --include-deps ansible), then check again.";

    /// <summary>The installed distros (wsl.exe -l -q); empty without WSL.</summary>
    public static async Task<IReadOnlyList<string>> DistrosAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(WslExe)) return [];
        try
        {
            var info = new ProcessStartInfo(WslExe);
            info.ArgumentList.Add("-l");
            info.ArgumentList.Add("-q");
            var (code, output) = await CaptureAsync(info, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            return code != 0 ? [] : [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(d => d.Trim('\0', '\uFEFF')).Where(d => d.Length > 0 && !d.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase))];
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or TimeoutException) { return []; }
    }
}

/// <summary>
/// Running on a control host over SSH: not available yet. It needs the saved SSH hosts (Hosts pane); the run tab lists it so the
/// option is visible, disabled with this reason.
/// </summary>
// NOTE: a stub. The SSH step implements it as an AnsibleShellRunner subclass: copy ansible/ to the host (or use a checkout there),
// map paths to that copy, start `ssh host sh -s` (or the in-app SSH client) with the script, and cancel with the same pid kill.
public sealed class SshAnsibleRunner : IAnsibleRunner
{
    public string Id => "ssh";
    public string Name => "Control host over SSH";

    public Task<AnsibleProbe> ProbeAsync(CancellationToken ct) =>
        Task.FromResult(new AnsibleProbe(false, "Requires SSH hosts: running on a control host over SSH comes with the saved SSH hosts.",
            "Until then, run on this computer or in WSL."));

    public Task<int> RunAsync(AnsibleRunRequest request, Action<string> line, CancellationToken ct) =>
        throw new NotSupportedException("Running over SSH needs saved SSH hosts.");
}
