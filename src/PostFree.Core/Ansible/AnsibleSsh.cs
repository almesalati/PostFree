using System.Globalization;
using System.Text;
using PostFree.Core.Ssh;

namespace PostFree.Core.Ansible;

/// <summary>
/// The control host's side of an SSH run: short commands, file uploads, and one streamed command with its stdin. <see cref="SshControlHost"/>
/// is a saved host over the workspace's pooled connection.
/// </summary>
public interface IAnsibleControlHost
{
    string Name { get; }
    Task<SshExecResult> RunAsync(string command, CancellationToken ct);
    /// <summary>Copies each local file to its remote path, creating the parent directories.</summary>
    Task UploadAsync(IReadOnlyList<(string Local, string Remote)> files, CancellationToken ct);
    /// <summary>Runs <paramref name="command"/> with <paramref name="stdin"/> as its input (then end of input); every output and error line goes to <paramref name="line"/>.</summary>
    Task<int?> StreamAsync(string command, string stdin, Action<string> line, CancellationToken ct);
}

/// <summary>
/// ansible-playbook on a saved SSH host (<see cref="Host"/>, picked in the run tab). A run makes a private temp directory there
/// (<c>mktemp -d</c>, mode 0700), copies the workspace's ansible/ folder into it over SFTP, and runs <see cref="AnsibleCommandLine.Build"/>'s
/// script there with the secrets (become and vault passwords, extra vars, a generated inventory) on its stdin. The script travels
/// base64-encoded, so it means the same to any login shell. Cancel sends TERM to the run's process group; the temp directory is
/// removed afterwards, whether the run succeeded, failed or was cancelled.
/// </summary>
// NOTE: the whole ansible/ folder is copied on every run (fine for playbooks and roles; a large files/ folder makes each run pay
// for it). The upgrade is a manifest of sizes and hashes kept on the host, copying only what changed.
public sealed class SshAnsibleRunner : IAnsibleRunner
{
    public const string ProbeScript = "command -v ansible-playbook >/dev/null 2>&1 || exit 127; ansible-playbook --version 2>&1 | head -n 1";
    const string Install = "On the control host: sudo apt install -y ansible, sudo dnf install ansible-core, or pipx install --include-deps ansible; then check again.";

    /// <summary>The control host; null until one is picked.</summary>
    public IAnsibleControlHost? Host { get; set; }

    public string Id => "ssh";
    public string Name => "Control host over SSH";

    /// <summary>How long Cancel waits for the run to end after TERM before closing the channel.</summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>A command that runs <paramref name="script"/> in sh, whatever the login shell (no quotes in it).</summary>
    public static string Sh(string script) => $"echo {Convert.ToBase64String(Encoding.UTF8.GetBytes(script))} | base64 -d | sh";

    /// <summary>pipx and pip --user put ansible-playbook in ~/.local/bin, which non-login SSH commands often lack on PATH.</summary>
    const string PathPrefix = "PATH=\"$HOME/.local/bin:$PATH\"; export PATH\n";

    /// <summary>Makes the private temp directory and prints its path.</summary>
    public static readonly string MakeDirCommand = Sh("umask 077; mktemp -d \"${TMPDIR:-/tmp}/postfree-ansible.XXXXXXXX\"");

    public async Task<AnsibleProbe> ProbeAsync(CancellationToken ct)
    {
        if (Host is not { } host) return new(false, "Pick a control host: a saved SSH host with Ansible installed.");
        try
        {
            var r = await host.RunAsync(Sh(PathPrefix + ProbeScript), ct).ConfigureAwait(false);
            if (r.ExitCode == 127) return new(false, $"ansible-playbook isn't installed on {host.Name}.", Install);
            if (r.ExitCode != 0) return new(false, $"{host.Name}: {FirstLine(r.Output + r.Error)}", Install);
            return new(true, $"{FirstLine(r.Output)} on {host.Name}");
        }
        catch (Exception ex) when (SshConnections.IsConnectError(ex))
        {
            return new(false, $"{host.Name}: {SshConnections.Describe(ex)}");
        }
    }

    public async Task<int> RunAsync(AnsibleRunRequest request, Action<string> line, CancellationToken ct)
    {
        var host = Host ?? throw new InvalidOperationException("Pick a control host first.");
        var made = await host.RunAsync(MakeDirCommand, ct).ConfigureAwait(false);
        var dir = made.Output.Trim();
        if (!made.Succeeded || !IsSafeDir(dir))
            throw new InvalidOperationException($"{host.Name}: couldn't make a temporary folder ({FirstLine(made.Error + made.Output)}).");
        try
        {
            var project = dir + "/project";
            var (script, stdin) = AnsibleCommandLine.Build(request, p => MapPath(request.ProjectDir, project, p));
            var files = Files(request.ProjectDir, project);
            line($"Copying {files.Count} file(s) to {host.Name}:{project}");
            await host.UploadAsync(files, ct).ConfigureAwait(false);
            return await StreamAsync(host, RunCommand(dir, script), stdin, line, ct).ConfigureAwait(false);
        }
        finally
        {
            // Also after a failure or a cancel; a dead connection leaves it (0700, in the host's temp folder) until its next cleanup.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await host.RunAsync(RemoveCommand(dir), cleanup.Token).ConfigureAwait(false); }
            catch (Exception ex) when (SshConnections.IsConnectError(ex)) { }
        }
    }

    /// <summary>Writes the script into the temp directory and runs it (its stdin is the run's).</summary>
    public static string RunCommand(string dir, string script) =>
        $"echo {Convert.ToBase64String(Encoding.UTF8.GetBytes(PathPrefix + script))} | base64 -d > {dir}/run.sh && sh {dir}/run.sh";

    public static string RemoveCommand(string dir) => $"rm -rf {dir}";

    /// <summary>TERM to the run's process group and its children (its trap removes the secret files), then to the script's shell.</summary>
    public static string KillCommand(int pid)
    {
        var p = pid.ToString(CultureInfo.InvariantCulture);
        return Sh($"pg=$(ps -o pgid= -p {p} 2>/dev/null | tr -d ' '); pkill -TERM -P {p} 2>/dev/null; [ -n \"$pg\" ] && [ \"$pg\" != 1 ] && kill -TERM -- -$pg 2>/dev/null; kill -TERM {p} 2>/dev/null; true");
    }

    async Task<int> StreamAsync(IAnsibleControlHost host, string command, string stdin, Action<string> line, CancellationToken ct)
    {
        var pid = 0;
        var missing = false;
        void OnLine(string text)
        {
            if (text.StartsWith(AnsibleCommandLine.PidMarker, StringComparison.Ordinal))
            {
                if (int.TryParse(text.AsSpan(AnsibleCommandLine.PidMarker.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var p)) Volatile.Write(ref pid, p);
                return;
            }
            if (text == AnsibleCommandLine.MissingMarker) { missing = true; return; }
            line(text);
        }
        using var channel = new CancellationTokenSource();
        var run = host.StreamAsync(command, stdin, OnLine, channel.Token);
        int? code;
        try { code = await run.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (Volatile.Read(ref pid) is var p and > 0)
            {
                try
                {
                    using var kill = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await host.RunAsync(KillCommand(p), kill.Token).ConfigureAwait(false);
                    await run.WaitAsync(Grace, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is TimeoutException || SshConnections.IsConnectError(ex)) { }
            }
            channel.Cancel(); // closes the channel (SSH.NET signals the command) if it still runs
            try { await run.ConfigureAwait(false); }
            catch (Exception ex) when (SshConnections.IsConnectError(ex)) { }
            throw;
        }
        if (missing) line($"ansible-playbook isn't installed on {host.Name}. {Install}");
        return code ?? 255; // no exit status: ended by a signal
    }

    /// <summary>The control host's path of a path under the project.</summary>
    /// <exception cref="InvalidOperationException">Outside the project (it isn't copied there).</exception>
    public static string MapPath(string projectDir, string remoteProject, string localPath)
    {
        var rel = Path.GetRelativePath(projectDir, localPath).Replace('\\', '/');
        if (rel == ".") return remoteProject;
        if (rel == ".." || rel.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(rel))
            throw new InvalidOperationException($"{localPath} is outside the Ansible folder, so it isn't copied to the control host.");
        return remoteProject + "/" + rel;
    }

    /// <summary>Every file of the project, with its path on the control host.</summary>
    public static IReadOnlyList<(string Local, string Remote)> Files(string projectDir, string remoteProject) =>
        !Directory.Exists(projectDir) ? []
        : [.. Directory.EnumerateFiles(projectDir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(f => (f, MapPath(projectDir, remoteProject, f)))];

    /// <summary>mktemp's answer: an absolute path of plain characters (it goes into commands unquoted).</summary>
    public static bool IsSafeDir(string dir) =>
        dir.Length > 1 && dir[0] == '/' && !dir.Contains("..", StringComparison.Ordinal) && dir.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-');

    static string FirstLine(string s) => s.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
}

/// <summary>A saved SSH host as the control host: the workspace's pooled connection for commands, an SFTP session for uploads.</summary>
public sealed class SshControlHost(SshConnections pool, SshTarget target) : IAnsibleControlHost
{
    public string Name => target.Name;

    public Task<SshExecResult> RunAsync(string command, CancellationToken ct) => pool.RunAsync(target, command, ct);

    public async Task UploadAsync(IReadOnlyList<(string Local, string Remote)> files, CancellationToken ct)
    {
        if (files.Count == 0) return;
        using var sftp = await pool.OpenSftpAsync(target, ct).ConfigureAwait(false);
        HashSet<string> dirs = new(StringComparer.Ordinal);
        foreach (var (local, remote) in files)
        {
            await EnsureAsync(remote[..remote.LastIndexOf('/')]).ConfigureAwait(false);
            var source = File.OpenRead(local);
            await using (source.ConfigureAwait(false))
                await sftp.Client.UploadFileAsync(source, remote, ct).ConfigureAwait(false);
        }

        async Task EnsureAsync(string dir)
        {
            if (dir.Length == 0 || dirs.Contains(dir)) return;
            if (!await sftp.Client.ExistsAsync(dir, ct).ConfigureAwait(false))
            {
                await EnsureAsync(dir[..Math.Max(0, dir.LastIndexOf('/'))]).ConfigureAwait(false);
                await sftp.Client.CreateDirectoryAsync(dir, ct).ConfigureAwait(false);
            }
            dirs.Add(dir);
        }
    }

    public async Task<int?> StreamAsync(string command, string stdin, Action<string> line, CancellationToken ct)
    {
        using var lease = await pool.ConnectAsync(target, ct).ConfigureAwait(false);
        using var cmd = lease.Client.CreateCommand(command);
        var run = cmd.ExecuteAsync(ct);
        try
        {
            var input = cmd.CreateInputStream();
            await using (input.ConfigureAwait(false))
                await input.WriteAsync(Encoding.UTF8.GetBytes(stdin), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or IOException or ObjectDisposedException) { } // it ended before reading its stdin; its output says why
        await Task.WhenAll(Pump(cmd.OutputStream), Pump(cmd.ExtendedOutputStream), run).ConfigureAwait(false);
        return cmd.ExitStatus;

        async Task Pump(Stream stream)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } text) line(text);
        }
    }
}
