using System.Collections.Concurrent;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using PostFree.Core.ServerOps;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(ServerOpsTabTests), DisableParallelization = true)]
public sealed class ServerOpsTabTestsCollection;

/// <summary>
/// The server tab and the log view on a scripted host (no SSH): overview facts, health and charts from two samples, services with a
/// sudo restart on a production host (the password on standard input, never in the command), processes sorted, as a tree and
/// killed, ports with a tunnel, docker containers and their logs; then a log view merging two hosts' journals by time with level
/// chips, search highlight, pause and jump; and hosts that aren't Linux.
/// </summary>
[Collection(nameof(ServerOpsTabTests))] // the static AppSettings.Current, Ui overrides and main windows
public sealed class ServerOpsTabTests
{
    /// <summary>A host that answers by command: canned outputs, recorded commands (with their standard input), streams the test feeds.</summary>
    sealed class FakeHost(string name) : IRemoteExec
    {
        public string Name { get; } = name;
        public string Kernel { get; set; } = "Linux";
        public ConcurrentQueue<(string Command, string? Input)> Ran { get; } = new();
        public ConcurrentDictionary<string, Channel<string>> Streams { get; } = new();
        public List<string> JournalLines { get; } = [];
        /// <summary>Streams running now.</summary>
        public int Active => _active;
        int _samples, _active;

        public Task<SshExecResult> RunAsync(string command, string? input, CancellationToken ct)
        {
            Ran.Enqueue((command, input));
            var output = command switch
            {
                LinuxStats.FactsCommand => Facts(Kernel),
                LinuxStats.SampleCommand => Sample(Interlocked.Increment(ref _samples)),
                Services.ListCommand => Units,
                Processes.ListCommand => Ps,
                Services.DockerListCommand => Containers,
                _ when command.Contains("systemctl status", StringComparison.Ordinal) => "● nginx.service - A high performance web server\n   Active: failed\n----- journal -----\nMay 01 boom",
                _ when command.Contains("ss -tulpn", StringComparison.Ordinal) => Sockets,
                _ => "",
            };
            return Task.FromResult(new SshExecResult(0, output, ""));
        }

        public async Task<int?> StreamAsync(string command, string? input, Action<string> line, CancellationToken ct)
        {
            Ran.Enqueue((command, input));
            var channel = Streams[command] = Channel.CreateUnbounded<string>();
            Interlocked.Increment(ref _active);
            try
            {
                await Task.Yield();
                if (command.StartsWith("journalctl", StringComparison.Ordinal)) foreach (var l in JournalLines) line(l);
                await foreach (var l in channel.Reader.ReadAllAsync(ct)) line(l);
                return 0;
            }
            finally { Interlocked.Decrement(ref _active); }
        }

        public Task<IReadOnlyList<string>> ListAsync(string directory, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(directory == "/var/log" ? ["nginx/", "syslog"] : ["access.log"]);
    }

    static string Facts(string kernel) => $"""
        @@uname
        {kernel} 6.8.0-45-generic x86_64
        @@os
        PRETTY_NAME="Ubuntu 24.04.1 LTS"
        @@id
        1000
        deploy
        @@host
        web1
        @@cpu
        4
        model name	: Test CPU
        @@uptime
        93784.51 370000.12
        @@df
        Filesystem     Type 1024-blocks     Used Available Capacity Mounted on
        /dev/sda1      ext4    50620216 46987104   3616728      93% /
        @@ip
        2: eth0    inet 10.0.0.5/24 brd 10.0.0.255 scope global eth0
        @@systemd
        yes
        ● nginx.service loaded failed failed A high performance web server
        @@docker
        /usr/bin/docker
        """;

    static string Sample(int n) => $"""
        @@uptime
        {1000 + n * 3} 1000.00
        @@stat
        cpu  {100 + n * 150} 0 0 {900 + n * 150} 0 0 0 0 0 0
        @@meminfo
        MemTotal:        8000000 kB
        MemAvailable:    2000000 kB
        SwapTotal:       0 kB
        SwapFree:        0 kB
        @@net/dev
          eth0: {n * 3_000_000} 100 0 0 0 0 0 0 {n * 300_000} 100 0 0 0 0 0 0
        @@diskstats
           8       0 sda 100 0 {n * 6000} 0 50 0 {n * 600} 0 0 0 0
        @@loadavg
        0.52 0.58 0.59 1/345 12345
        """;

    const string Units = """
        [{"unit":"ssh.service","load":"loaded","active":"active","sub":"running","description":"OpenBSD Secure Shell server"},{"unit":"nginx.service","load":"loaded","active":"failed","sub":"failed","description":"A high performance web server"},{"unit":"apt-daily.timer","load":"loaded","active":"active","sub":"waiting","description":"Daily apt"}]
        @@files
        nginx.service enabled enabled
        """;

    const string Ps = """
            1     0 root              0.0  0.1 12000 /sbin/init
          800     1 root              0.0  0.2 20000 nginx: master process
          801   800 deploy            9.5  0.5 400000 nginx: worker process
          900     1 deploy            1.0  1.0 80000 python3 app.py
        @@uptime
        100 10
        @@hz
        100
        @@stat
        """;

    const string Sockets = """
        tcp   LISTEN 0      4096             0.0.0.0:5432       0.0.0.0:*    users:(("postgres",pid=1201,fd=6))
        tcp   LISTEN 0      128                 [::]:22            [::]:*    users:(("sshd",pid=950,fd=4))
        """;

    const string Containers = """
        {"ID":"0123456789abcdef","Image":"nginx:1.27","Names":"web","Ports":"0.0.0.0:8080->80/tcp","State":"running","Status":"Up 2 hours"}
        {"ID":"fedcba987654","Image":"redis:7","Names":"cache","Ports":"","State":"exited","Status":"Exited (0) 3 days ago"}
        """;

    static string Journal(int second, int priority, string message) =>
        $$"""{"__REALTIME_TIMESTAMP":"{{new DateTimeOffset(2024, 5, 1, 10, 0, second, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1000}}","PRIORITY":"{{priority}}","MESSAGE":"{{message}}","SYSLOG_IDENTIFIER":"app","_PID":"7"}""";

    static async Task Settle(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task Until(Func<bool> done, string what, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Settle(1);
            await Task.Delay(20);
        }
        await Settle();
    }

    /// <summary>A workspace with two Linux hosts (web1 in prod, with a stored password, on port 1 so a tunnel fails fast) and a Windows one.</summary>
    static async Task WithWorkspace(Func<MainViewModel, Window, Dictionary<string, FakeHost>, Task> body)
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-ops-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Ops");
        var store = new WorkspaceStore(root);
        store.Save(new HostModel { Name = "web1", Address = "127.0.0.1", Port = 1, User = "deploy", Environment = "prod", Os = HostOs.Linux }, store.HostsPath);
        store.Save(new HostModel { Name = "web2", Address = "127.0.0.1", Port = 1, User = "deploy", Os = HostOs.Linux }, store.HostsPath);
        store.Save(new HostModel { Name = "win", Address = "127.0.0.1", Port = 1, Os = HostOs.Windows }, store.HostsPath);
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1400, Height = 900 };
        window.Show();
        await Settle();
        var fakes = new Dictionary<string, FakeHost> { ["web1"] = new("web1"), ["web2"] = new("web2"), ["win"] = new("win") };
        try
        {
            await main.OpenRecentCommand.ExecuteAsync(root);
            await main.Workspace!.Hosts.WhenIdle;
            main.Workspace.RemoteExecOverride = h => fakes[h.Name];
            WorkspaceViewModel.RegisterServerActions();
            await body(main, window, fakes);
        }
        finally
        {
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            try { window.Close(); }
            finally { (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null); }
            HostActions.Unregister(WorkspaceViewModel.ManageServerAction);
            HostActions.Unregister(WorkspaceViewModel.RemoteLogsAction);
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public Task Server_tab_overview_services_processes_ports_and_docker() => Sta.Run(() => WithWorkspace(async (main, window, fakes) =>
    {
        var ws = main.Workspace!;
        var hosts = ws.Hosts;
        var web1 = hosts.Hosts.Single(h => h.Name == "web1");
        hosts.SetSecret(web1.Id, "password", "s3cret pw");
        var fake = fakes["web1"];

        // The host menu has both entries; Manage server opens (and focuses) one tab per host.
        var manage = HostActions.For(web1).Single(a => a.Id == WorkspaceViewModel.ManageServerAction);
        Assert.Contains(HostActions.For(web1), a => a.Id == WorkspaceViewModel.RemoteLogsAction);
        Assert.DoesNotContain(HostActions.For(hosts.Hosts.Single(h => h.Name == "win")), a => a.Id == WorkspaceViewModel.RemoteLogsAction);
        Assert.All(HostActions.All, a => Assert.True(Enum.TryParse<Symbol>(a.Icon, out _), a.Icon));
        await hosts.RunActionAsync(manage, web1);
        var tab = Assert.IsType<ServerTabViewModel>(ws.SelectedTab);
        await hosts.RunActionAsync(manage, web1);
        Assert.Single(ws.Tabs.OfType<ServerTabViewModel>());
        tab.Interval = "2 s";

        // Overview: facts, health (a full disk, a failed unit), then charts from two samples.
        await Until(() => tab.Facts is not null && tab.Cards.Count > 0, "the facts");
        Assert.True(tab.IsLinux && tab.HasDocker && tab.IsProduction);
        Assert.Contains(tab.Cards, c => c.Value == "Ubuntu 24.04.1 LTS");
        Assert.Contains(tab.Cards, c => c.Value == "4 × Test CPU");
        Assert.Equal(["/ is 93 % full", "1 failed unit"], tab.Health.Select(h => h.Item.Title));
        Assert.Equal("/", Assert.Single(tab.Disks).Mount);
        Assert.Equal("eth0", Assert.Single(tab.Interfaces).Label);
        var view = Assert.Single(window.GetVisualDescendants().OfType<ServerView>());
        await Until(() => tab.CpuHistory.Length >= 1, "two samples", seconds: 20);
        Assert.Equal(50, tab.CpuHistory[^1]); // 150 of 300 ticks busy
        Assert.Equal(1_000_000, tab.RxHistory[^1]); // 3 MB over 3 s
        Assert.Equal("75 %", tab.MemText[..4]); // 2 of 8 GB available
        Assert.Contains(view.GetVisualDescendants().OfType<Sparkline>(), s => s.Values is { Count: > 0 });

        // Services: failed first; details; a restart on prod asks, then runs through sudo with the password on stdin only.
        tab.ShowHealthCommand.Execute(tab.Health.Single(h => h.Item.Title == "1 failed unit"));
        Assert.Equal(ServerTabViewModel.ServicesTab, tab.SubTab);
        await Until(() => tab.Services.Count == 2, "the services");
        Assert.Equal(["nginx.service", "ssh.service"], tab.Services.Select(s => s.Name));
        Assert.Equal(("SystemFillColorCriticalBrush", "enabled"), (tab.Services[0].Brush, tab.Services[0].FileState));
        tab.UnitType = "all";
        Assert.Equal(3, tab.Services.Count);
        tab.ServiceFilter = "ssh";
        Assert.Equal("ssh.service", Assert.Single(tab.Services).Name);
        tab.ServiceFilter = "";
        tab.SelectedService = tab.Services.Single(s => s.Name == "nginx.service");
        await Until(() => tab.ServiceDetails.Contains("journal", StringComparison.Ordinal), "the unit details");
        var asked = new List<string>();
        Ui.ContentDialogOverride = d => { asked.Add(d.Title?.ToString() ?? ""); return Task.FromResult(FAContentDialogResult.Primary); };
        await tab.ServiceActionCommand.ExecuteAsync("restart");
        Assert.Equal(["Production host"], asked);
        var restart = fake.Ran.Single(r => r.Command.Contains("systemctl restart", StringComparison.Ordinal));
        Assert.StartsWith("sudo -S -p '' -- sh -c ", restart.Command, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", restart.Command, StringComparison.Ordinal);
        Assert.Equal("s3cret pw\n", restart.Input);
        Assert.StartsWith("Restart nginx.service: done", tab.Status, StringComparison.Ordinal);
        await tab.ServiceActionCommand.ExecuteAsync("start"); // not destructive: no question
        Assert.Single(asked);

        // Processes: by CPU, by memory, as a tree, filtered; kill asks for the signal (own process: no sudo).
        tab.SubTab = ServerTabViewModel.ProcessesTab;
        await Until(() => tab.ProcessRows.Count == 4, "the processes");
        Assert.Equal(801, tab.ProcessRows[0].Pid);
        tab.ProcessSort = "PID";
        Assert.Equal([1, 800, 801, 900], tab.ProcessRows.Select(r => r.Pid));
        tab.ProcessTree = true;
        Assert.Equal([(1, 0.0), (800, 14.0), (801, 28.0), (900, 14.0)], tab.ProcessRows.Select(r => (r.Pid, r.Indent)));
        tab.ProcessFilter = "worker";
        Assert.Equal([1, 800, 801], tab.ProcessRows.Select(r => r.Pid));
        tab.SelectedProcess = tab.ProcessRows.Single(r => r.Pid == 801);
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Secondary); // Kill
        await tab.KillCommand.ExecuteAsync(null);
        Assert.Contains(fake.Ran, r => r.Command == "kill -KILL 801" && r.Input is null);
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);

        // Ports: listeners sorted; a tunnel to one goes to the Remote hosts tunnels (and fails here: nothing listens on port 1).
        tab.SubTab = ServerTabViewModel.PortsTab;
        await Until(() => tab.Sockets.Count == 2, "the ports");
        Assert.Equal([22, 5432], tab.Sockets.Select(s => s.Port));
        Assert.Contains(fake.Ran, r => r.Command.StartsWith("sudo -S", StringComparison.Ordinal) && r.Command.Contains("ss -tulpn", StringComparison.Ordinal));
        await tab.OpenTunnelCommand.ExecuteAsync(tab.Sockets[1]);
        var tunnel = Assert.Single(hosts.Tunnels);
        Assert.Equal(("127.0.0.1", 5432), (tunnel.Spec.TargetHost, tunnel.Spec.TargetPort));
        hosts.StopTunnel(tunnel);

        // Docker: running first; restart asks on prod; Logs opens the container's log in a log view.
        tab.SubTab = ServerTabViewModel.DockerTab;
        await Until(() => tab.Containers.Count == 2, "the containers");
        Assert.Equal(["web", "cache"], tab.Containers.Select(c => c.Name));
        tab.SelectedContainer = tab.Containers[0];
        await tab.ContainerActionCommand.ExecuteAsync("restart");
        Assert.Contains(fake.Ran, r => r.Command == "docker restart -- '0123456789ab'");
        tab.ContainerLogsCommand.Execute(null);
        var logs = Assert.IsType<RemoteLogsTabViewModel>(ws.SelectedTab);
        await Until(() => fake.Streams.ContainsKey("docker logs -t --tail 500 -f 'web'"), "the container log stream");
        Assert.Equal("Logs · web1 · web", logs.Title);
        logs.CloseCommand.Execute(null);

        // Closing the tab stops its sampling.
        ws.SelectedTab = tab;
        tab.CloseCommand.Execute(null);
        await Settle();
        var count = fake.Ran.Count;
        await Task.Delay(2500);
        Assert.Equal(count, fake.Ran.Count);
    }));

    [Fact]
    public Task Logs_tab_merges_hosts_filters_searches_pauses_and_jumps() => Sta.Run(() => WithWorkspace(async (main, window, fakes) =>
    {
        var ws = main.Workspace!;
        var hosts = ws.Hosts;
        fakes["web1"].JournalLines.AddRange([Journal(1, 6, "started"), Journal(3, 3, "boom one")]);
        fakes["web2"].JournalLines.AddRange([Journal(2, 4, "slow"), Journal(4, 6, "fine")]);

        await hosts.RunActionAsync(HostActions.For(hosts.Hosts.Single(h => h.Name == "web1")).Single(a => a.Id == WorkspaceViewModel.RemoteLogsAction), hosts.Hosts.Single(h => h.Name == "web1"));
        var tab = Assert.IsType<RemoteLogsTabViewModel>(ws.SelectedTab);
        await Until(() => tab.Rows.Count == 2, "web1's journal");
        Assert.Contains(fakes["web1"].Ran, r => r.Command == "journalctl -o json --no-pager -n 500 -f");
        Assert.Equal(["INFO", "ERROR"], tab.Rows.Select(r => r.LevelText));
        Assert.Equal("app[7]", tab.Rows[0].Origin);
        Assert.False(tab.ShowSource);

        // A second host's journal merges in by time.
        tab.AddSourceCommand.Execute(null);
        var second = tab.SelectedSource!;
        second.Host = hosts.Hosts.Single(h => h.Name == "web2");
        second.PriorityIndex = 5; // 4 warning and above
        tab.ApplyCommand.Execute(null);
        await Until(() => tab.Rows.Count == 4, "web2's journal");
        Assert.Contains(fakes["web2"].Ran, r => r.Command == "journalctl -o json --no-pager -n 500 -p 4 -f");
        Assert.Equal(["started", "slow", "boom one", "fine"], tab.Rows.Select(r => r.Text));
        Assert.Equal(["web1 · journal", "web2 · journal", "web1 · journal", "web2 · journal"], tab.Rows.Select(r => r.Source));
        Assert.True(tab.ShowSource);
        Assert.Equal("Logs · web1, web2", tab.Title);
        var view = Assert.Single(window.GetVisualDescendants().OfType<RemoteLogsView>());
        await Settle();
        Assert.Contains(view.GetVisualDescendants().OfType<HighlightText>(), t => t.Value == "slow");

        // A line streamed later lands where its time puts it (between earlier ones).
        fakes["web1"].Streams.Single(s => s.Key.StartsWith("journalctl", StringComparison.Ordinal)).Value.Writer.TryWrite(Journal(2, 2, "late crit"));
        await Until(() => tab.Rows.Count == 5, "the streamed line");
        Assert.Equal(["started", "slow", "late crit", "boom one", "fine"], tab.Rows.Select(r => r.Text));

        // Level chips and search (with the match highlighted).
        tab.SelectLevelCommand.Execute(tab.Levels.Single(c => c.Label == "Error"));
        await Until(() => tab.Rows.Count == 2, "the error filter");
        Assert.Equal(["late crit", "boom one"], tab.Rows.Select(r => r.Text));
        tab.SelectLevelCommand.Execute(tab.Levels[0]);
        tab.Search = "bo+m";
        tab.IsRegex = true;
        await Until(() => tab.Rows.Count == 1, "the search");
        Assert.Equal("1 of 5 lines", tab.Summary);
        await Settle();
        var text = Assert.Single(view.GetVisualDescendants().OfType<HighlightText>(), t => t.Value == "boom one");
        Assert.Contains(text.Inlines!.OfType<Run>(), r => r.Text == "boom" && r.Classes.Contains("match"));
        tab.Search = "(";
        await Until(() => tab.SearchError is not null, "the bad pattern");
        tab.Search = "";
        await Until(() => tab.Rows.Count == 5, "the cleared search");

        // Pause holds new lines; resume adds them.
        tab.TogglePauseCommand.Execute(null);
        fakes["web2"].Streams.Single(s => s.Key.StartsWith("journalctl", StringComparison.Ordinal)).Value.Writer.TryWrite(Journal(9, 4, "while paused"));
        await Until(() => tab.PendingText == "1 new", "the held line");
        Assert.Equal(5, tab.Rows.Count);
        tab.TogglePauseCommand.Execute(null);
        Assert.Equal("while paused", tab.Rows[^1].Text);

        // Jump to a time: the first line at or after it, and following stops.
        tab.JumpTo = new DateTimeOffset(2024, 5, 1, 10, 0, 3, TimeSpan.Zero).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture);
        tab.JumpCommand.Execute(null);
        Assert.Equal(("boom one", false), (tab.SelectedRow?.Text, tab.IsFollowing));
        tab.IsWrapped = true;
        await Settle();
        Assert.All(view.GetVisualDescendants().OfType<HighlightText>(), t => Assert.Equal(Avalonia.Media.TextWrapping.Wrap, t.TextWrapping));

        // A file source: the picker lists /var/log over SFTP; a folder opens, a file is picked.
        tab.AddSourceCommand.Execute(null);
        var file = tab.SelectedSource!;
        file.KindIndex = (int)LogSourceKind.File;
        await tab.BrowseCommand.ExecuteAsync(null);
        Assert.Equal(["../", "nginx/", "syslog"], file.Files);
        await tab.BrowseCommand.ExecuteAsync("nginx/");
        Assert.Equal(("/var/log/nginx", "access.log"), (file.FilesDirectory, file.Files[^1]));
        await tab.BrowseCommand.ExecuteAsync("access.log");
        Assert.Equal("/var/log/nginx/access.log", file.Path);
        file.UseSudo = true;
        tab.ApplyCommand.Execute(null);
        await Until(() => fakes["web2"].Ran.Any(r => r.Command.Contains("tail -n 500 -F", StringComparison.Ordinal)), "the file stream");
        Assert.Contains(fakes["web2"].Ran, r => r.Command == "sudo -n -- sh -c 'tail -n 500 -F '\\''/var/log/nginx/access.log'\\'''");

        // Removing a source drops its lines; closing the tab ends the streams.
        tab.RemoveSourceCommand.Execute(tab.Sources[1]);
        await Until(() => tab.Rows.All(r => r.Source.StartsWith("web1", StringComparison.Ordinal)), "web2's lines to go");
        Assert.Equal((1, 1), (fakes["web1"].Active, fakes["web2"].Active)); // web1's journal, web2's file
        tab.CloseCommand.Execute(null);
        await Until(() => fakes["web1"].Active == 0 && fakes["web2"].Active == 0, "the streams to end");
    }));

    [Fact]
    public Task Hosts_that_are_not_linux_get_a_note() => Sta.Run(() => WithWorkspace(async (main, window, fakes) =>
    {
        var ws = main.Workspace!;
        var win = ws.OpenServer(ws.Hosts.Hosts.Single(h => h.Name == "win"));
        await Settle(6);
        Assert.True(win.IsUnsupported);
        Assert.False(win.IsLinux);
        Assert.Empty(fakes["win"].Ran); // nothing is run on it
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("covers Linux hosts", StringComparison.Ordinal) == true);

        fakes["web2"].Kernel = "Darwin";
        var mac = ws.OpenServer(ws.Hosts.Hosts.Single(h => h.Name == "web2"));
        await Until(() => mac.IsUnsupported, "the uname check");
        Assert.Contains("Darwin", mac.Unsupported, StringComparison.Ordinal);
        Assert.Single(fakes["web2"].Ran); // the facts only
    }));
}
