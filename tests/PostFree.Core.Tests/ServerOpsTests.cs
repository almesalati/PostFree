using PostFree.Core.ServerOps;

namespace PostFree.Core.Tests;

/// <summary>
/// Server management over SSH without a server: the parsers against output captured from Ubuntu and Debian hosts (facts, /proc
/// counters into rates, df, systemctl JSON and table, ps with /proc ticks, ss, docker), sudo command building, the health summary,
/// remote log lines (journal JSON, docker, syslog, nginx, JSON lines) and the merge order and cap of the log buffer.
/// </summary>
public sealed class ServerOpsTests
{
    const string Facts = """
        @@uname
        Linux 6.8.0-45-generic x86_64
        @@os
        PRETTY_NAME="Ubuntu 24.04.1 LTS"
        NAME="Ubuntu"
        VERSION_ID="24.04"
        @@id
        1000
        deploy
        @@host
        web1
        @@cpu
        4
        model name	: Intel(R) Xeon(R) CPU E5-2680 v4 @ 2.40GHz
        @@uptime
        93784.51 370000.12
        @@df
        Filesystem     Type 1024-blocks     Used Available Capacity Mounted on
        /dev/sda1      ext4    50620216 46987104   3616728      93% /
        /dev/sdb1      xfs    104806400 10480640  94325760      10% /srv/data files
        @@ip
        1: lo    inet 127.0.0.1/8 scope host lo\       valid_lft forever preferred_lft forever
        2: eth0    inet 10.0.0.5/24 brd 10.0.0.255 scope global eth0\       valid_lft forever preferred_lft forever
        2: eth0    inet6 fe80::1/64 scope link \       valid_lft forever preferred_lft forever
        @@systemd
        yes
        ● nginx.service loaded failed failed A high performance web server
        @@docker
        /usr/bin/docker
        """;

    [Fact]
    public void Facts_are_parsed_and_assessed()
    {
        var f = LinuxStats.ParseFacts(Facts);
        Assert.True(f.IsLinux);
        Assert.Equal(("6.8.0-45-generic", "x86_64", "Ubuntu 24.04.1 LTS", "web1", "deploy", false), (f.KernelRelease, f.Machine, f.OsName, f.HostName, f.User, f.IsRoot));
        Assert.Equal((4, "Intel(R) Xeon(R) CPU E5-2680 v4 @ 2.40GHz"), (f.CpuCount, f.CpuModel));
        Assert.Equal(26, (int)f.Uptime.TotalHours);
        Assert.Equal(["/", "/srv/data files"], f.Disks.Select(d => d.Mount));
        Assert.Equal((93, 3616728L), (f.Disks[0].UsePercent, f.Disks[0].AvailableKb));
        var eth0 = Assert.Single(f.Interfaces);
        Assert.Equal("eth0", eth0.Name);
        Assert.Equal(["10.0.0.5/24", "fe80::1/64"], eth0.Addresses);
        Assert.True(f.HasSystemd && f.HasDocker);
        Assert.Equal(["nginx.service"], f.FailedUnits);

        var health = LinuxStats.Assess(f, new ProcSample { Load5 = 9, Load1 = 10, Load15 = 8, SwapTotalKb = 1000, SwapFreeKb = 100, MemTotalKb = 1000, MemAvailableKb = 50 });
        Assert.Equal(["/ is 93 % full", "High load", "Swap 90 % used", "Memory nearly exhausted", "1 failed unit"], health.Select(h => h.Title));
        Assert.Equal([OpsSeverity.Warning, OpsSeverity.Critical, OpsSeverity.Critical, OpsSeverity.Warning, OpsSeverity.Critical], health.Select(h => h.Severity));
        Assert.Equal(1, health[^1].Section);
        Assert.Equal(OpsSeverity.Ok, Assert.Single(LinuxStats.Assess(f with { Disks = [], FailedUnits = [] }, null)).Severity);

        // A Windows shell prints no sections.
        Assert.False(LinuxStats.ParseFacts("@@uname; uname -srm; echo @@os\r\n'uname' is not recognized\r\n").IsLinux);
    }

    static string Sample(double uptime, long user, long idle, long rx, long tx, long sdaRead, long sdaWrite) => $"""
        @@uptime
        {uptime} 1000.00
        @@stat
        cpu  {user} 0 0 {idle} 0 0 0 0 0 0
        cpu0 1 2 3 4 5 6 7 8 9 10
        intr 12345
        @@meminfo
        MemTotal:        8000000 kB
        MemFree:          500000 kB
        MemAvailable:    2000000 kB
        SwapTotal:       1000000 kB
        SwapFree:         750000 kB
        @@net/dev
        Inter-|   Receive                                                |  Transmit
         face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed
            lo: 999999 10 0 0 0 0 0 0 999999 10 0 0 0 0 0 0
          eth0: {rx} 100 0 0 0 0 0 0 {tx} 100 0 0 0 0 0 0
        @@diskstats
           8       0 sda 100 0 {sdaRead} 0 50 0 {sdaWrite} 0 0 0 0
           8       1 sda1 100 0 {sdaRead} 0 50 0 {sdaWrite} 0 0 0 0
         259       0 nvme0n1 1 0 0 0 1 0 0 0 0 0 0
         259       1 nvme0n1p1 1 0 999 0 1 0 999 0 0 0 0
           7       0 loop0 1 0 999 0 1 0 999 0 0 0 0
         253       0 dm-0 1 0 999 0 1 0 999 0 0 0 0
        @@loadavg
        0.52 0.58 0.59 1/345 12345
        """;

    [Fact]
    public void Proc_counters_become_rates()
    {
        var a = LinuxStats.ParseSample(Sample(1000, 100, 900, 1_000_000, 500_000, 2000, 4000));
        var b = LinuxStats.ParseSample(Sample(1002, 160, 940, 3_000_000, 900_000, 6000, 8000));
        Assert.Equal((8000000L, 2000000L, 75.0, 25.0), (a.MemTotalKb, a.MemAvailableKb, a.MemUsedPercent, a.SwapUsedPercent));
        Assert.Equal((1_000_000L, 500_000L), (a.NetRx, a.NetTx)); // loopback left out
        Assert.Equal((2000L * 512, 4000L * 512), (a.DiskRead, a.DiskWrite)); // whole disks only: no partitions, loop or dm
        Assert.Equal((0.52, 0.58, 0.59), (a.Load1, a.Load5, a.Load15));

        var r = LinuxStats.Rates(a, b);
        Assert.Equal(60.0, r.CpuPercent); // 60 of 100 ticks busy
        Assert.Equal((1_000_000.0, 200_000.0), (r.NetRxPerSec, r.NetTxPerSec));
        Assert.Equal((4000 * 512 / 2.0, 4000 * 512 / 2.0), (r.DiskReadPerSec, r.DiskWritePerSec));
        Assert.Equal(0, LinuxStats.Rates(b, a with { Uptime = 1003 }).NetRxPerSec); // a counter that went back counts as zero
        Assert.Equal(default, LinuxStats.Rates(b, b));
    }

    [Fact]
    public void Systemd_units_from_json_and_table()
    {
        var json = """
            [{"unit":"nginx.service","load":"loaded","active":"failed","sub":"failed","description":"A high performance web server"},{"unit":"ssh.service","load":"loaded","active":"active","sub":"running","description":"OpenBSD Secure Shell server"},{"unit":"apt-daily.timer","load":"loaded","active":"active","sub":"waiting","description":"Daily apt download activities"}]
            @@files
            nginx.service                              enabled         enabled
            ssh.service                                disabled        enabled
            """;
        var units = Services.ParseUnits(json);
        Assert.Equal(["nginx.service", "ssh.service", "apt-daily.timer"], units.Select(u => u.Name));
        Assert.True(units[0].IsFailed);
        Assert.Equal(("service", "enabled", "disabled", ""), (units[0].Type, units[0].FileState, units[1].FileState, units[2].FileState));
        Assert.Equal("timer", units[2].Type);

        // systemd before 246: --output=json is ignored and the table comes with its header and legend.
        var table = """
              UNIT                     LOAD   ACTIVE SUB     DESCRIPTION
            ● cron.service             loaded failed failed  Regular background program processing daemon
              ssh.service              loaded active running OpenBSD Secure Shell server

            LOAD   = Reflects whether the unit definition was properly loaded.
            ACTIVE = The high-level unit activation state, i.e. generalization of SUB.
            @@files
            """;
        var old = Services.ParseUnits(table);
        Assert.Equal(["cron.service", "ssh.service"], old.Select(u => u.Name));
        Assert.Equal(("failed", "Regular background program processing daemon"), (old[0].Active, old[0].Description));

        Assert.Equal("systemctl restart -- 'my unit.service'", Services.ActionCommand("restart", "my unit.service"));
        Assert.Throws<ArgumentException>(() => Services.ActionCommand("rm -rf", "x"));
    }

    [Fact]
    public void Processes_cpu_from_ticks_and_tree()
    {
        static string Ps(double uptime, long nginxTicks) => $"""
                1     0 root              0.0  0.1 12000 /sbin/init splash
              800     1 root              0.0  0.2 20000 nginx: master process /usr/sbin/nginx
              801   800 www-data          1.5  0.5 40000 nginx: worker process
              900     1 deploy            0.1  1.0 80000 /usr/bin/python3 app.py --name "a b"
            @@uptime
            {uptime} 10.0
            @@hz
            100
            @@stat
            1 (systemd) S 0 1 1 0 -1 4194560 1 1 0 0 10 20 0 0
            801 (nginx: worker (x)) S 800 1 1 0 -1 4194560 1 1 0 0 {nginxTicks} 0 0 0
            """;
        var first = Processes.Parse(Ps(100, 1000));
        Assert.Equal([1, 800, 801, 900], first.Processes.Select(p => p.Pid));
        var worker = first.Processes[2];
        Assert.Equal((800, "www-data", 1.5, 40000L, "nginx: worker process", 1000L), (worker.Ppid, worker.User, worker.Cpu, worker.RssKb, worker.Command, worker.Ticks));
        Assert.Equal("/usr/bin/python3 app.py --name \"a b\"", first.Processes[3].Command);

        var second = Processes.Parse(Ps(102, 1100), first);
        Assert.Equal(50.0, second.Processes[2].Cpu); // 100 ticks at 100 Hz over 2 s: half a CPU

        var byCpu = Comparison((RemoteProcess a, RemoteProcess b) => b.Cpu.CompareTo(a.Cpu) is var c and not 0 ? c : a.Pid.CompareTo(b.Pid));
        var tree = Processes.Tree(second.Processes, byCpu);
        Assert.Equal([(1, 0), (800, 1), (801, 2), (900, 1)], tree.Select(r => (r.Process.Pid, r.Depth)));
        var filtered = Processes.Tree(second.Processes, byCpu, p => p.Command.Contains("worker", StringComparison.Ordinal));
        Assert.Equal([1, 800, 801], filtered.Select(r => r.Process.Pid)); // the path to the match

        Assert.Equal("kill -TERM 801", Processes.KillCommand(801, "TERM"));
        Assert.Throws<ArgumentException>(() => Processes.KillCommand(1, "9; reboot"));
    }

    static Comparison<RemoteProcess> Comparison(Comparison<RemoteProcess> c) => c;

    [Fact]
    public void Listening_sockets()
    {
        var output = """
            udp   UNCONN 0      0          127.0.0.53%lo:53         0.0.0.0:*    users:(("systemd-resolve",pid=623,fd=13))
            tcp   LISTEN 0      4096             0.0.0.0:5432       0.0.0.0:*    users:(("postgres",pid=1201,fd=6))
            tcp   LISTEN 0      128                 [::]:22            [::]:*    users:(("sshd",pid=950,fd=4),("sshd",pid=951,fd=4))
            tcp   LISTEN 0      511            10.0.0.5:80          0.0.0.0:*
            """;
        var s = Processes.ParseSockets(output);
        Assert.Equal([22, 53, 80, 5432], s.Select(x => x.Port));
        Assert.Equal(("tcp", "LISTEN", "[::]", "sshd", 950), (s[0].Protocol, s[0].State, s[0].Address, s[0].Process, s[0].Pid));
        Assert.Equal(("udp", "127.0.0.53", "systemd-resolve"), (s[1].Protocol, s[1].Address, s[1].Process));
        Assert.Equal(("", (int?)null, "10.0.0.5"), (s[2].Process, s[2].Pid, s[2].TunnelHost));
        Assert.Equal(("127.0.0.1", "0.0.0.0:5432", "[::]:22"), (s[3].TunnelHost, s[3].Local, s[0].Local));
        Assert.Equal("127.0.0.1", s[0].TunnelHost);
    }

    [Fact]
    public void Docker_containers()
    {
        var output = """
            {"Command":"\"nginx\"","CreatedAt":"2024-05-01 10:00:00 +0000 UTC","ID":"0123456789abcdef0123","Image":"nginx:1.27","Names":"web","Ports":"0.0.0.0:8080->80/tcp","State":"running","Status":"Up 2 hours"}
            {"ID":"fedcba987654","Image":"redis:7","Names":"cache","Ports":"","State":"exited","Status":"Exited (0) 3 days ago"}
            not json
            """;
        var c = Services.ParseContainers(output);
        Assert.Equal(["web", "cache"], c.Select(x => x.Name));
        Assert.Equal(("0123456789ab", true, "0.0.0.0:8080->80/tcp"), (c[0].Id, c[0].IsRunning, c[0].Ports));
        Assert.False(c[1].IsRunning);
        Assert.True(Services.IsDockerPermissionError("permission denied while trying to connect to the Docker daemon socket at unix:///var/run/docker.sock"));
        Assert.Equal("docker restart -- 'web'", Services.DockerActionCommand("restart", "web"));
    }

    [Fact]
    public void Sudo_keeps_the_password_out_of_the_command()
    {
        var (cmd, input) = Sudo.Build("systemctl restart 'nginx.service'", "pa'ss word", isRoot: false);
        Assert.Equal("sudo -S -p '' -- sh -c 'systemctl restart '\\''nginx.service'\\'''", cmd);
        Assert.DoesNotContain("pa'ss", cmd, StringComparison.Ordinal);
        Assert.Equal("pa'ss word\n", input);
        Assert.Equal(("sudo -n -- sh -c 'kill -TERM 5'", (string?)null), Sudo.Build("kill -TERM 5", null, isRoot: false));
        Assert.Equal(("kill -TERM 5", (string?)null), Sudo.Build("kill -TERM 5", "secret", isRoot: true));
        Assert.Contains("store the host's password", Sudo.Explain("sudo: a password is required"));
        Assert.Null(Sudo.Explain("Failed to restart nginx.service: Unit nginx.service not found."));
    }

    // ---- logs ----

    static readonly DateTimeOffset Arrived = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Journal_entries()
    {
        var e = RemoteLogs.Parse(LogSourceKind.Journal,
            """{"__REALTIME_TIMESTAMP":"1714557600123456","PRIORITY":"3","MESSAGE":"Failed to start nginx","_SYSTEMD_UNIT":"init.scope","SYSLOG_IDENTIFIER":"systemd","_PID":"1"}""", 7, "web1", Arrived);
        Assert.Equal((7L, RemoteLogLevel.Error, "Failed to start nginx", "web1", "init.scope (systemd[1])"), (e.Seq, e.Level, e.Text, e.Source, e.Origin));
        Assert.Equal(new DateTimeOffset(2024, 5, 1, 10, 0, 0, 123, TimeSpan.Zero).AddTicks(4560), e.Time);
        var bytes = RemoteLogs.Parse(LogSourceKind.Journal, """{"PRIORITY":"6","MESSAGE":[104,105]}""", 1, "", Arrived);
        Assert.Equal(("hi", RemoteLogLevel.Info, Arrived), (bytes.Text, bytes.Level, bytes.Time));
        Assert.Equal(RemoteLogLevel.Critical, RemoteLogs.FromPriority(0));
        Assert.Equal(RemoteLogLevel.Debug, RemoteLogs.FromPriority(7));

        Assert.Equal("journalctl -o json --no-pager -n 200 -u 'nginx.service' -p 4 --since '-1h' -b -f",
            RemoteLogs.Command(new LogQuery { Lines = 200, Unit = "nginx.service", Priority = 4, Since = "-1h", ThisBoot = true }));
        Assert.Equal("journalctl -o json --no-pager -n 500 --until 'today'", RemoteLogs.Command(new LogQuery { Until = "today" })); // a fixed end doesn't follow
        Assert.Equal("tail -n 100 -F '/var/log/my app.log'", RemoteLogs.Command(new LogQuery { Kind = LogSourceKind.File, Lines = 100, Path = "/var/log/my app.log" }));
        Assert.Equal("docker logs -t --tail 50 'web'", RemoteLogs.Command(new LogQuery { Kind = LogSourceKind.Docker, Lines = 50, Path = "web", Follow = false }));
    }

    [Theory]
    [InlineData("""10.0.0.1 - - [01/May/2024:10:00:00 +0000] "GET /api HTTP/1.1" 502 157 "-" "curl/8.5" """, RemoteLogLevel.Error, "2024-05-01T10:00:00+00:00")]
    [InlineData("""10.0.0.1 - bob [01/May/2024:10:00:01 +0200] "POST /login HTTP/1.1" 401 0 """, RemoteLogLevel.Warning, "2024-05-01T10:00:01+02:00")]
    [InlineData("""10.0.0.1 - - [01/May/2024:10:00:02 +0000] "GET / HTTP/1.1" 200 612 """, RemoteLogLevel.Info, "2024-05-01T10:00:02+00:00")]
    [InlineData("""{"level":"warn","time":"2024-05-01T10:00:03.5Z","msg":"slow query"}""", RemoteLogLevel.Warning, "2024-05-01T10:00:03.5+00:00")]
    [InlineData("""{"level":50,"time":1714557604000,"msg":"boom"}""", RemoteLogLevel.Error, "2024-05-01T10:00:04+00:00")]
    [InlineData("""{"log":{"level":"debug"},"@timestamp":"2024-05-01T10:00:05Z"}""", RemoteLogLevel.Debug, "2024-05-01T10:00:05+00:00")]
    [InlineData("""{"msg":"ERROR: no level field, a word"}""", RemoteLogLevel.Error, null)]
    [InlineData("2024-05-01T10:00:06.123456789Z WARN connection reset", RemoteLogLevel.Warning, "2024-05-01T10:00:06.1234567+00:00")]
    [InlineData("time=2024-05-01T10:00:07Z level=error msg=\"disk full\"", RemoteLogLevel.Error, null)]
    [InlineData("[2024-05-01 10:00:08,250+00:00] INFO Started", RemoteLogLevel.Info, "2024-05-01T10:00:08.25+00:00")]
    [InlineData("nothing to see, 0 errors here", RemoteLogLevel.Unknown, null)]
    public void Text_lines_level_and_time(string line, RemoteLogLevel level, string? time)
    {
        Assert.Equal(level, RemoteLogs.Detect(line, out var t));
        if (time is not null) Assert.Equal(DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture), t);
    }

    [Fact]
    public void Syslog_nginx_error_and_docker_lines()
    {
        var sys = RemoteLogs.Text("May  1 10:00:00 web1 CRON[123]: (root) CMD (run-parts /etc/cron.hourly)", 1, "", Arrived);
        Assert.Equal((5, 1, 10), (sys.Time.Month, sys.Time.Day, sys.Time.Hour));
        Assert.Equal(RemoteLogLevel.Unknown, sys.Level);
        var kernel = RemoteLogs.Text("May 12 10:00:00 web1 kernel: [  1.0] WARNING: CPU: 0 PID: 1 at foo", 2, "", Arrived);
        Assert.Equal((12, RemoteLogLevel.Warning), (kernel.Time.Day, kernel.Level));
        var ngx = RemoteLogs.Text("2024/05/01 10:00:00 [error] 1234#0: *1 connect() failed (111: Connection refused)", 3, "", Arrived);
        Assert.Equal((RemoteLogLevel.Error, 2024, 10), (ngx.Level, ngx.Time.Year, ngx.Time.Hour));
        var docker = RemoteLogs.Parse(LogSourceKind.Docker, "2024-05-01T10:00:00.123456789Z {\"level\":\"error\",\"msg\":\"x\"}", 4, "web", Arrived);
        Assert.Equal((RemoteLogLevel.Error, "{\"level\":\"error\",\"msg\":\"x\"}"), (docker.Level, docker.Text));
        Assert.Equal(new DateTimeOffset(2024, 5, 1, 10, 0, 0, TimeSpan.Zero).AddTicks(1234567), docker.Time);
        var plain = RemoteLogs.Parse(LogSourceKind.File, "just text", 5, "", Arrived);
        Assert.Equal((Arrived, RemoteLogLevel.Unknown), (plain.Time, plain.Level));
    }

    [Fact]
    public void Buffer_merges_streams_by_time_and_drops_the_oldest()
    {
        var t0 = new DateTimeOffset(2024, 5, 1, 10, 0, 0, TimeSpan.Zero);
        long seq = 0;
        RemoteLogEntry E(string host, int second) => new(++seq, t0.AddSeconds(second), RemoteLogLevel.Info, host, $"{host}@{second}");
        var buffer = new RemoteLogBuffer(capacity: 6);
        Assert.Equal(0, buffer.Add([E("a", 1), E("a", 3), E("a", 5)]));
        // Another host's backlog lands between, out of order within its batch too; an equal time keeps arrival order.
        Assert.Equal(0, buffer.Add([E("b", 4), E("b", 2), E("b", 3)]));
        Assert.Equal(["a@1", "b@2", "a@3", "b@3", "b@4", "a@5"], buffer.Items.Select(e => e.Text));
        Assert.Equal(2, buffer.Add([E("a", 6), E("b", 7)]));
        Assert.Equal(["a@3", "b@3", "b@4", "a@5", "a@6", "b@7"], buffer.Items.Select(e => e.Text));
        Assert.Equal(1, buffer.Add([E("c", 0)])); // older than everything kept: in, then the oldest goes (itself)
        Assert.Equal("a@3", buffer.Items[0].Text);
        Assert.Equal(3, RemoteLogs.InsertAt(buffer.Items, new RemoteLogEntry(long.MaxValue, t0.AddSeconds(4), RemoteLogLevel.Info, "", "")));
    }

    /// <summary>
    /// Against a real Linux server: <c>PF_SSH_HOST=host:port PF_SSH_USER=u PF_SSH_PASSWORD=p dotnet test --project tests/PostFree.Core.Tests
    /// --filter-class "*ServerOpsTests" -- --explicit only</c>. Reads the facts, two samples, units, processes and sockets, and streams
    /// a few journal lines, through the commands the server tab and the log view use.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task Live_server_facts_samples_lists_and_journal()
    {
        var hostPort = Environment.GetEnvironmentVariable("PF_SSH_HOST") ?? "127.0.0.1:2222";
        var (host, port) = (hostPort.Split(':')[0], int.Parse(hostPort.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
        var target = new Ssh.SshTarget(Guid.NewGuid(), "live", host, port, Environment.GetEnvironmentVariable("PF_SSH_USER") ?? "test",
            Ssh.SshAuthKind.Password, null, Environment.GetEnvironmentVariable("PF_SSH_PASSWORD") ?? "test", null, null);
        var root = Path.Combine(Path.GetTempPath(), "pf-ops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, Storage.WorkspaceStore.LocalDir));
        using var pool = new Ssh.SshConnections(Ssh.KnownHosts.ForWorkspace(root)) { ConfirmHostKey = _ => Task.FromResult(true) };
        IRemoteExec exec = new SshRemoteExec(pool, () => target);
        var ct = TestContext.Current.CancellationToken;

        var facts = LinuxStats.ParseFacts((await exec.RunAsync(LinuxStats.FactsCommand, null, ct)).Output);
        Assert.True(facts.IsLinux, facts.Kernel);
        Assert.True(facts.CpuCount > 0);
        Assert.NotEmpty(facts.Disks);
        var a = LinuxStats.ParseSample((await exec.RunAsync(LinuxStats.SampleCommand, null, ct)).Output);
        await Task.Delay(1100, ct);
        var b = LinuxStats.ParseSample((await exec.RunAsync(LinuxStats.SampleCommand, null, ct)).Output);
        Assert.True(a.MemTotalKb > 0 && b.Uptime > a.Uptime);
        Assert.InRange(LinuxStats.Rates(a, b).CpuPercent, 0, 100);
        Assert.NotEmpty(Processes.Parse((await exec.RunAsync(Processes.ListCommand, null, ct)).Output).Processes);
        _ = Processes.ParseSockets((await exec.RunAsync(Processes.SocketsCommand, null, ct)).Output);
        var (sudo, input) = Sudo.Build("id -u", target.Password, isRoot: false);
        Assert.DoesNotContain(target.Password!, sudo, StringComparison.Ordinal);
        var asRoot = await exec.RunAsync(sudo, input, ct);
        Assert.True(asRoot.ExitCode == 0, asRoot.Error);
        Assert.Equal("0", asRoot.Output.Trim());
        var (wrong, wrongInput) = Sudo.Build("id -u", "not-the-password", isRoot: false);
        Assert.Equal("sudo refused the host's stored password.", Sudo.Explain((await exec.RunAsync(wrong, wrongInput, ct)).Error));
        if (facts.HasSystemd)
        {
            Assert.NotEmpty(Services.ParseUnits((await exec.RunAsync(Services.ListCommand, null, ct)).Output));
            List<string> lines = [];
            await exec.StreamAsync(RemoteLogs.Command(new LogQuery { Lines = 5, Follow = false }), null, lines.Add, ct);
            Assert.All(lines.Where(l => l.StartsWith('{')), l => Assert.NotEqual(default, RemoteLogs.Journal(l, 1, "live", default).Time));
        }
    }
}
