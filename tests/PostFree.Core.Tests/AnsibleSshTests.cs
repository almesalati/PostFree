using System.Text;
using System.Text.Json;
using PostFree.Core.Ansible;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>
/// Ansible on a saved SSH host, with a fake control host: the temp directory, the upload, the script and its stdin (no secret in a
/// command), cancel by process group, cleanup after success, failure and cancel; and the inventory generated from the saved hosts.
/// </summary>
public sealed class AnsibleSshTests : IDisposable
{
    const string Dir = "/tmp/postfree-ansible.Ab12Cd34";
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-ansible-ssh-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>A control host that records what it is asked; the streamed command does what <see cref="Stream"/> says.</summary>
    sealed class FakeHost : IAnsibleControlHost
    {
        public string Name => "ctl";
        public List<string> Commands { get; } = [];
        public List<(string Local, string Remote)> Uploaded { get; } = [];
        public string? StreamCommand, Stdin;
        public Exception? UploadError;
        public SshExecResult ProbeResult = new(0, "ansible-playbook [core 2.17.1]\n  config file = None\n", "");
        public Func<Action<string>, CancellationToken, Task<int?>> Stream = (line, _) =>
        {
            line(AnsibleCommandLine.PidMarker + "4242");
            line("PLAY RECAP ****");
            return Task.FromResult<int?>(0);
        };
        public readonly TaskCompletionSource Killed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SshExecResult> RunAsync(string command, CancellationToken ct)
        {
            Commands.Add(command);
            if (command == SshAnsibleRunner.MakeDirCommand) return Task.FromResult(new SshExecResult(0, Dir + "\n", ""));
            if (command == SshAnsibleRunner.KillCommand(4242)) Killed.TrySetResult();
            if (Decode(command).Contains("ansible-playbook --version", StringComparison.Ordinal)) return Task.FromResult(ProbeResult);
            return Task.FromResult(new SshExecResult(0, "", ""));
        }

        public Task UploadAsync(IReadOnlyList<(string Local, string Remote)> files, CancellationToken ct)
        {
            if (UploadError is { } e) throw e;
            Uploaded.AddRange(files);
            return Task.CompletedTask;
        }

        public Task<int?> StreamAsync(string command, string stdin, Action<string> line, CancellationToken ct)
        {
            (StreamCommand, Stdin) = (command, stdin);
            return Stream(line, ct);
        }
    }

    /// <summary>The script inside "echo &lt;base64&gt; | base64 -d …" (other commands as they are).</summary>
    static string Decode(string command) =>
        command.StartsWith("echo ", StringComparison.Ordinal) ? Encoding.UTF8.GetString(Convert.FromBase64String(command.Split(' ')[1])) : command;

    string Project()
    {
        var dir = Path.Combine(_root, "ansible");
        Directory.CreateDirectory(Path.Combine(dir, "roles", "web", "tasks"));
        File.WriteAllText(Path.Combine(dir, "site.yml"), "---\n- hosts: all\n");
        File.WriteAllText(Path.Combine(dir, "roles", "web", "tasks", "main.yml"), "---\n");
        return dir;
    }

    AnsibleRunRequest Request() => new()
    {
        ProjectDir = Project(), Playbook = "site.yml", Limit = "web1", ExtraVars = "app_version=1.4",
        BecomePassword = "hunter2-become", VaultPassword = "v4ult-secret", InventoryJson = """{"all":{"hosts":{"web1":{"ansible_host":"10.0.0.5"}}}}""",
    };

    [Fact]
    public async Task A_run_uploads_the_project_streams_with_secrets_on_stdin_and_removes_its_temp_dir()
    {
        var host = new FakeHost();
        var runner = new SshAnsibleRunner { Host = host };
        List<string> lines = [];
        var code = await runner.RunAsync(Request(), lines.Add, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        Assert.Equal(["Copying 2 file(s) to ctl:" + Dir + "/project", "PLAY RECAP ****"], lines); // the pid marker is not output
        Assert.Equal(SshAnsibleRunner.MakeDirCommand, host.Commands[0]);
        Assert.Contains("umask 077; mktemp -d", Decode(SshAnsibleRunner.MakeDirCommand), StringComparison.Ordinal);
        Assert.Equal(SshAnsibleRunner.RemoveCommand(Dir), host.Commands[^1]);
        Assert.Equal([$"{Dir}/project/roles/web/tasks/main.yml", $"{Dir}/project/site.yml"], host.Uploaded.Select(f => f.Remote).Order(StringComparer.Ordinal));

        // The command and its script carry no secret; the secrets (and the generated inventory) are the stdin's lines.
        var script = Decode(host.StreamCommand!);
        Assert.EndsWith($"> {Dir}/run.sh && sh {Dir}/run.sh", host.StreamCommand, StringComparison.Ordinal);
        foreach (var secret in new[] { "hunter2-become", "v4ult-secret", "app_version", "10.0.0.5" })
        {
            Assert.DoesNotContain(secret, host.StreamCommand, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, script, StringComparison.Ordinal);
            Assert.DoesNotContain(host.Commands, c => c.Contains(secret, StringComparison.Ordinal) || Decode(c).Contains(secret, StringComparison.Ordinal));
        }
        Assert.Contains($"cd {Dir}/project || exit 2", script, StringComparison.Ordinal);
        Assert.Contains($"export ANSIBLE_ROLES_PATH={Dir}/project/roles", script, StringComparison.Ordinal);
        Assert.Contains("PATH=\"$HOME/.local/bin:$PATH\"", script, StringComparison.Ordinal);
        Assert.Contains("ansible-playbook site.yml --limit web1 -e \"@$pf_d/extra.json\" -e \"@$pf_d/become.json\" --vault-password-file \"$pf_d/vault\" -i \"$pf_d/inventory.json\"",
            script, StringComparison.Ordinal);
        var stdin = host.Stdin!.Split('\n');
        Assert.Equal(5, stdin.Length); // four lines, then the end
        Assert.Equal("""{"ansible_become_password":"hunter2-become"}""", stdin[1]);
        Assert.Equal("v4ult-secret", stdin[2]);
        Assert.StartsWith("{\"all\"", stdin[3], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_temp_dir_is_removed_after_a_failed_upload_and_a_failed_run()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new FakeHost { UploadError = new IOException("disk full") };
        var runner = new SshAnsibleRunner { Host = host };
        await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Request(), _ => { }, ct));
        Assert.Equal(SshAnsibleRunner.RemoveCommand(Dir), host.Commands[^1]);
        Assert.Null(host.StreamCommand);

        host = new FakeHost { Stream = (_, _) => Task.FromResult<int?>(2) };
        runner.Host = host;
        Assert.Equal(2, await runner.RunAsync(Request(), _ => { }, ct));
        Assert.Equal(SshAnsibleRunner.RemoveCommand(Dir), host.Commands[^1]);

        host = new FakeHost { Stream = (_, _) => Task.FromResult<int?>(null) }; // ended by a signal
        runner.Host = host;
        Assert.Equal(255, await runner.RunAsync(Request(), _ => { }, ct));
    }

    [Fact]
    public async Task Cancel_terms_the_remote_process_group_then_removes_the_temp_dir()
    {
        var host = new FakeHost();
        host.Stream = async (line, ct) =>
        {
            line(AnsibleCommandLine.PidMarker + "4242");
            line("TASK [slow] ****");
            await host.Killed.Task.WaitAsync(ct);
            return null; // TERM ended it
        };
        var runner = new SshAnsibleRunner { Host = host, Grace = TimeSpan.FromSeconds(5) };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = runner.RunAsync(Request(), l => { if (l.StartsWith("TASK", StringComparison.Ordinal)) cts.Cancel(); }, cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        var kill = Decode(SshAnsibleRunner.KillCommand(4242));
        Assert.Contains("kill -TERM -- -$pg", kill, StringComparison.Ordinal);
        Assert.Contains("pkill -TERM -P 4242", kill, StringComparison.Ordinal);
        Assert.Equal([SshAnsibleRunner.KillCommand(4242), SshAnsibleRunner.RemoveCommand(Dir)], host.Commands[^2..]);
    }

    [Fact]
    public async Task The_probe_asks_for_a_control_host_then_checks_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var runner = new SshAnsibleRunner();
        Assert.StartsWith("Pick a control host", (await runner.ProbeAsync(ct)).Summary);
        var host = new FakeHost();
        runner.Host = host;
        var probe = await runner.ProbeAsync(ct);
        Assert.True(probe.Available, probe.Summary);
        Assert.Equal("ansible-playbook [core 2.17.1] on ctl", probe.Summary);
        host.ProbeResult = new SshExecResult(127, "", "");
        probe = await runner.ProbeAsync(ct);
        Assert.False(probe.Available);
        Assert.Contains("isn't installed on ctl", probe.Summary, StringComparison.Ordinal);
        Assert.NotNull(probe.Help);
    }

    [Fact]
    public void Paths_outside_the_project_and_odd_temp_dirs_are_refused()
    {
        Assert.Equal("/r/p", SshAnsibleRunner.MapPath(_root, "/r/p", _root));
        Assert.Equal("/r/p/a/b.yml", SshAnsibleRunner.MapPath(_root, "/r/p", Path.Combine(_root, "a", "b.yml")));
        Assert.Throws<InvalidOperationException>(() => SshAnsibleRunner.MapPath(_root, "/r/p", Path.GetTempPath()));
        Assert.True(SshAnsibleRunner.IsSafeDir(Dir));
        Assert.False(SshAnsibleRunner.IsSafeDir("/tmp/x; rm -rf ~"));
        Assert.False(SshAnsibleRunner.IsSafeDir("relative"));
        Assert.False(SshAnsibleRunner.IsSafeDir("/tmp/../etc"));
    }

    /// <summary>
    /// Against a real server (as <c>HostsTests.Live_server_trust_exec_pool_and_tunnel</c>): <c>PF_SSH_HOST=host:port PF_SSH_USER=u
    /// PF_SSH_PASSWORD=p dotnet test --project tests/PostFree.Core.Tests --filter-class "*AnsibleSshTests" -- --explicit only</c>.
    /// Makes the private temp dir, uploads into it, streams a command with stdin, and removes it. Ansible isn't needed.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task Live_control_host_temp_dir_upload_stdin_and_cleanup()
    {
        var ct = TestContext.Current.CancellationToken;
        var hostPort = Environment.GetEnvironmentVariable("PF_SSH_HOST") ?? "127.0.0.1:2222";
        var (address, port) = (hostPort.Split(':')[0], int.Parse(hostPort.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
        var target = new SshTarget(Guid.NewGuid(), "live", address, port, Environment.GetEnvironmentVariable("PF_SSH_USER") ?? "test",
            SshAuthKind.Password, null, Environment.GetEnvironmentVariable("PF_SSH_PASSWORD") ?? "test", null, null);
        using var pool = new SshConnections(KnownHosts.ForWorkspace(_root)) { ConfirmHostKey = _ => Task.FromResult(true) };
        var host = new SshControlHost(pool, target);

        var dir = (await host.RunAsync(SshAnsibleRunner.MakeDirCommand, ct)).Output.Trim();
        Assert.True(SshAnsibleRunner.IsSafeDir(dir), dir);
        Assert.Equal("700", (await host.RunAsync($"stat -c %a {dir} 2>/dev/null || stat -f %Lp {dir}", ct)).Output.Trim());
        var project = Project();
        await host.UploadAsync(SshAnsibleRunner.Files(project, dir + "/project"), ct);
        List<string> lines = [];
        var code = await host.StreamAsync(SshAnsibleRunner.RunCommand(dir, $"IFS= read -r a; echo \"got $a\"; test -f {dir}/project/roles/web/tasks/main.yml"), "secret-line\n", lines.Add, ct);
        Assert.Equal(0, code);
        Assert.Contains("got secret-line", lines);
        await host.RunAsync(SshAnsibleRunner.RemoveCommand(dir), ct);
        Assert.NotEqual(0, (await host.RunAsync($"test -e {dir}", ct)).ExitCode);

        // Cancel's kill: TERM to the process group of a running script ends it (sleep included).
        dir = (await host.RunAsync(SshAnsibleRunner.MakeDirCommand, ct)).Output.Trim();
        var pid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = host.StreamAsync(SshAnsibleRunner.RunCommand(dir, $"echo \"{AnsibleCommandLine.PidMarker}$$\"; sleep 60; echo done"), "",
            l => { if (l.StartsWith(AnsibleCommandLine.PidMarker, StringComparison.Ordinal)) pid.TrySetResult(int.Parse(l[AnsibleCommandLine.PidMarker.Length..], System.Globalization.CultureInfo.InvariantCulture)); }, ct);
        var p = await pid.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        var started = DateTime.UtcNow;
        await host.RunAsync(SshAnsibleRunner.KillCommand(p), ct);
        await slow.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        await host.RunAsync(SshAnsibleRunner.RemoveCommand(dir), ct);

        // The runner end to end, without Ansible there: the probe says so, a run exits 127 and leaves no temp folder.
        var runner = new SshAnsibleRunner { Host = new Recording(host) };
        var probe = await runner.ProbeAsync(ct);
        Assert.False(probe.Available);
        Assert.Contains("isn't installed on live", probe.Summary, StringComparison.Ordinal);
        List<string> output = [];
        Assert.Equal(127, await runner.RunAsync(Request(), output.Add, ct));
        Assert.Contains(output, l => l.Contains("isn't installed on live", StringComparison.Ordinal));
        var made = ((Recording)runner.Host).Made!;
        Assert.NotEqual(0, (await host.RunAsync($"test -e {made}", ct)).ExitCode);
    }

    /// <summary>
    /// A real Ansible run on a control host that has it: <c>PF_ANSIBLE_HOST=host:port PF_SSH_USER=u PF_SSH_PASSWORD=p dotnet test --project
    /// tests/PostFree.Core.Tests --filter-class "*AnsibleSshTests" -- --explicit only</c> (the user's password doubles as the become
    /// password). The playbook is built through the model as the builder does, runs against the control host itself, and its output parses
    /// into results and a recap.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task Live_real_playbook_built_in_the_model_runs_on_the_control_host()
    {
        var ct = TestContext.Current.CancellationToken;
        var hostPort = Environment.GetEnvironmentVariable("PF_ANSIBLE_HOST") ?? "127.0.0.1:2224";
        var (address, port) = (hostPort.Split(':')[0], int.Parse(hostPort.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
        var password = Environment.GetEnvironmentVariable("PF_SSH_PASSWORD") ?? "test";
        var target = new SshTarget(Guid.NewGuid(), "live", address, port, Environment.GetEnvironmentVariable("PF_SSH_USER") ?? "test",
            SshAuthKind.Password, null, password, null, null);
        using var pool = new SshConnections(KnownHosts.ForWorkspace(_root)) { ConfirmHostKey = _ => Task.FromResult(true) };
        var host = new Recording(new SshControlHost(pool, target));
        var runner = new SshAnsibleRunner { Host = host };
        Assert.True((await runner.ProbeAsync(ct)).Available);

        var marker = $"/tmp/pf-ansible-{Guid.NewGuid():N}.txt";
        var play = new AnsiblePlay { Name = "Live check", Hosts = "all" };
        play.SetPlain("gather_facts", "false");
        var hello = AnsibleTask.New("ansible.builtin.debug", "Say hello");
        hello.SetArg("msg", new YamlDotNet.RepresentationModel.YamlScalarNode("hello {{ app_version }}"));
        var who = AnsibleTask.New("ansible.builtin.command", "Who am I as root");
        who.SetArg("cmd", new YamlDotNet.RepresentationModel.YamlScalarNode("id -u"));
        who.SetPlain("become", "true");
        who.SetString("register", "who");
        who.SetPlain("changed_when", "false");
        var check = AnsibleTask.New("ansible.builtin.assert", "Root it is");
        check.SetArg("that", new YamlDotNet.RepresentationModel.YamlSequenceNode(new YamlDotNet.RepresentationModel.YamlScalarNode("who.stdout == '0'")));
        var write = AnsibleTask.New("ansible.builtin.copy", "Write the marker");
        write.SetArg("dest", new YamlDotNet.RepresentationModel.YamlScalarNode(marker));
        write.SetArg("content", new YamlDotNet.RepresentationModel.YamlScalarNode("built in the model\n"));
        play.Tasks.AddRange([hello, who, check, write]);
        var book = new AnsiblePlaybook();
        book.Plays.Add(play);
        var dir = Path.Combine(_root, "ansible");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "live.yml"), book.ToYaml());

        List<string> lines = [];
        var code = await runner.RunAsync(new AnsibleRunRequest
        {
            ProjectDir = dir, Playbook = "live.yml", ExtraVars = "app_version=1.4", BecomePassword = password,
            InventoryJson = """{"all":{"hosts":{"localhost":{"ansible_connection":"local","ansible_python_interpreter":"/usr/bin/python3"}}}}""",
        }, lines.Add, ct);
        var result = AnsibleRunResult.Parse(lines);
        Assert.True(code == 0, string.Join('\n', lines));
        Assert.Contains(lines, l => l.Contains("hello 1.4", StringComparison.Ordinal));
        var recap = Assert.Single(result.Recap);
        Assert.Equal(("localhost", 4, 1, 0), (recap.Host, recap.Ok, recap.Changed, recap.Failed));
        Assert.Equal(["Say hello", "Who am I as root", "Root it is", "Write the marker"], result.Tasks.Select(t => t.Task));
        Assert.Equal(AnsibleHostStatus.Changed, result.Tasks[^1].Hosts["localhost"]);
        Assert.Equal("built in the model", (await host.RunAsync($"cat {marker}; rm -f {marker}", ct)).Output.Trim());
        Assert.NotEqual(0, (await host.RunAsync($"test -e {host.Made}", ct)).ExitCode); // the temp folder is gone
    }

    /// <summary>A control host that remembers the temp folder the runner made.</summary>
    sealed class Recording(IAnsibleControlHost inner) : IAnsibleControlHost
    {
        public string? Made;
        public string Name => inner.Name;
        public async Task<SshExecResult> RunAsync(string command, CancellationToken ct)
        {
            var r = await inner.RunAsync(command, ct);
            if (command == SshAnsibleRunner.MakeDirCommand) Made = r.Output.Trim();
            return r;
        }
        public Task UploadAsync(IReadOnlyList<(string Local, string Remote)> files, CancellationToken ct) => inner.UploadAsync(files, ct);
        public Task<int?> StreamAsync(string command, string stdin, Action<string> line, CancellationToken ct) => inner.StreamAsync(command, stdin, line, ct);
    }

    [Fact]
    public void Saved_hosts_become_inventory_entries_with_groups_vars_and_proxyjump()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var prod = new HostGroup { Name = "Production" };
        store.Save(prod, store.HostsPath);
        var web = new HostGroup { Name = "Web Servers" };
        store.Save(web, prod.Path);
        var bastion = new HostModel { Name = "bastion", Address = "bastion.example.com", Port = 2222, User = "ops", Auth = SshAuthKind.DefaultKeys };
        store.Save(bastion, store.HostsPath);
        var web1 = new HostModel
        {
            Name = "Web 1", Address = "{{webIp}}", User = "deploy", Auth = SshAuthKind.PrivateKey, KeyPath = "~/.ssh/id_web",
            Labels = ["nginx", "web-servers"], Environment = "prod", JumpHosts = [bastion.Id],
        };
        store.Save(web1, web.Path);
        var db = new HostModel { Name = "db1", Address = "10.0.0.7", Auth = SshAuthKind.PrivateKey, KeyPath = "keys/db", JumpHosts = [Guid.NewGuid()] };
        store.Save(db, prod.Path);
        store.Save(new HostModel { Name = "win1", Address = "10.0.0.9", Protocols = new() { Ssh = false, Rdp = new() } }, store.HostsPath);

        var source = new SavedHostsInventorySource(store.LoadHosts(), s => s == "{{webIp}}" ? "10.0.0.5" : s, _root);
        var hosts = source.Hosts().ToDictionary(h => h.Name);
        Assert.Equal(["bastion", "db1", "web-1"], hosts.Keys.Order(StringComparer.Ordinal)); // win1: remote desktop only

        var w = hosts["web-1"];
        Assert.Equal(["production", "web_servers", "nginx", "prod"], w.Groups); // folders (every level), labels, environment
        Assert.Equal([("ansible_host", "10.0.0.5"), ("ansible_user", "deploy"), ("ansible_ssh_private_key_file", "~/.ssh/id_web"),
            ("ansible_ssh_common_args", "-o ProxyJump=ops@bastion.example.com:2222")], w.Vars);
        Assert.Equal([("ansible_host", "bastion.example.com"), ("ansible_port", "2222"), ("ansible_user", "ops")], hosts["bastion"].Vars);
        Assert.Empty(hosts["bastion"].Groups);
        // A relative key is the workspace's; a missing jump host leaves the ProxyJump out.
        Assert.Equal([("ansible_host", "10.0.0.7"), ("ansible_ssh_private_key_file", Path.GetFullPath(Path.Combine(_root, "keys/db")))], hosts["db1"].Vars);

        // As one line of JSON for a run: the YAML inventory plugin's shape.
        var json = source.ToJson();
        Assert.DoesNotContain('\n', json);
        using var doc = JsonDocument.Parse(json);
        var all = doc.RootElement.GetProperty("all");
        Assert.Equal("bastion.example.com", all.GetProperty("hosts").GetProperty("bastion").GetProperty("ansible_host").GetString());
        var production = all.GetProperty("children").GetProperty("production");
        Assert.Equal("-o ProxyJump=ops@bastion.example.com:2222", production.GetProperty("hosts").GetProperty("web-1").GetProperty("ansible_ssh_common_args").GetString());
        Assert.True(all.GetProperty("children").GetProperty("nginx").GetProperty("hosts").TryGetProperty("web-1", out _));
    }
}
