using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Threading;
using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Server;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Collaboration end to end through the view-models the windows bind to, against the compose server on localhost:8080
/// (<c>docker compose -f docker/compose.yaml up -d --build</c> with <c>Admin__Email</c>/<c>Admin__Password</c> set to
/// <see cref="AdminEmail"/>/<see cref="AdminPassword"/>, or the POSTFREE_TEST_ADMIN_* variables). Skipped when it isn't running.
/// Every UI-thread step is measured: none may take over <see cref="StallBudgetMs"/>.
/// </summary>
[Collection(nameof(CollaborationTests))] // one at a time: they share session.bin and settings.json
public sealed class CollaborationTests
{
    const string Url = "http://localhost:8080";
    const string Password = "Collab-Pass-123!";
    const double StallBudgetMs = 50;
    static readonly string AdminEmail = Environment.GetEnvironmentVariable("POSTFREE_TEST_ADMIN_EMAIL") ?? "admin@postfree.test";
    static readonly string AdminPassword = Environment.GetEnvironmentVariable("POSTFREE_TEST_ADMIN_PASSWORD") ?? "Admin-Pass-123!";

    static readonly Lazy<Task<bool>> ServerUp = new(() => Task.Run(async () =>
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            return (await http.GetAsync(Url + "/health")).IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
    }));

    static async Task RequireServer()
    {
        if (!await ServerUp.Value) Assert.Skip($"No PostFree server at {Url} (docker compose -f docker/compose.yaml up -d)");
    }

    // ---- Account ----

    [Fact]
    public Task Sign_up_sign_in_errors_sign_out_and_resume_after_restart() => Sta.Run(async () =>
    {
        await RequireServer();
        await using var cleanup = new Cleanup();
        using var stalls = StallMeter.Start();

        // The admin opens sign-up from the administration window (a server with an admin starts admin-only).
        var admin = await SignedIn(AdminEmail, AdminPassword);
        var adminVm = new ServerAdminViewModel(admin.Session) { Section = AdminSection.Settings };
        await Until(() => !adminVm.SettingsState.IsBusy, "admin settings");
        adminVm.IsAdminOnlyRegistration = true;
        await Until(() => adminVm.Registration == RegistrationMode.AdminOnly && !adminVm.SettingsState.IsBusy, "admin-only registration");
        var email = NewEmail("ann");
        var user = NewUser();
        Assert.NotEqual("", await SignIn(user.Session, email, Password, register: true));
        Assert.False(user.Session.IsSignedIn);
        adminVm.IsOpenRegistration = true;
        await Until(() => adminVm.Registration == RegistrationMode.Open && !adminVm.SettingsState.IsBusy, "open registration");
        Assert.Equal("", adminVm.SettingsState.Error);
        admin.Session.SignOut();

        Assert.Equal("", await SignIn(user.Session, email, Password, register: true, displayName: "Ann Lee"));
        Assert.True(user.Session.IsSignedIn);
        Assert.Equal("Ann Lee", user.Session.UserLabel);
        Assert.Equal("AL", user.Main.Initials);

        user.Main.SignOutCommand.Execute(null);
        Assert.False(user.Session.IsSignedIn);

        var wrong = await SignIn(user.Session, email, "not-the-password");
        Assert.False(user.Session.IsSignedIn);
        Assert.Equal("Wrong email or password.", wrong);

        var unreachable = await SignIn(user.Session, email, Password, url: "http://127.0.0.1:1");
        Assert.StartsWith("Can't reach http://127.0.0.1:1", unreachable);

        Assert.Equal("", await SignIn(user.Session, email, Password));
        Assert.True(user.Session.IsOnline);

        // Restart: a new shell resumes from session.bin, refreshing the expired (never sent) access token.
        await Until(() => File.Exists(Path.Combine(Program.AppDataPath, "session.bin")), "session.bin");
        await Task.Delay(300); // the persist write runs on the pool
        var restarted = NewUser(user.Settings);
        await restarted.Main.StartServerAsync();
        Assert.True(restarted.Session.IsSignedIn);
        Assert.True(restarted.Session.IsOnline);
        Assert.Equal(email, restarted.Session.Me!.Email);
        Assert.NotNull(await restarted.Session.GitCredentialsAsync());
        restarted.Session.SignOut();
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(Program.AppDataPath, "session.bin")));

        stalls.AssertUnder(StallBudgetMs);
    });

    // ---- Publish, invite, clone, realtime, sync ----

    [Fact]
    public Task Publish_invite_clone_then_realtime_and_git_changes_reach_open_tabs() => Sta.Run(async () =>
    {
        await RequireServer();
        using var temp = new TempDir();
        await using var cleanup = new Cleanup();
        using var stalls = StallMeter.Start();
        var a = await SignedUp("owner");
        var b = await SignedUp("editor");

        // A publishes a local workspace.
        var wsA = await OpenLocal(a, temp.Create("a", out var rootA));
        Assert.Equal(SyncState.LocalOnly, a.Main.SyncState);
        var serverA = new ServerWorkspacesViewModel(a.Main, a.Session, a.Settings);
        await serverA.RefreshCommand.ExecuteAsync(null);
        stalls.Phase("publish");
        await serverA.PublishCurrentCommand.ExecuteAsync(null);
        Assert.True(wsA.HasRemote);
        Assert.StartsWith("Synced", wsA.SyncStatus);
        Assert.Equal(SyncState.Synced, a.Main.SyncState);
        Assert.Equal(serverA.Workspaces.Single().Id, serverA.Selected!.Id);

        // Invite B as editor; B redeems and opens (clones) it.
        serverA.NewInviteRole = WorkspaceRole.Editor;
        await serverA.CreateInviteCommand.ExecuteAsync(null);
        Assert.NotEqual("", serverA.LastInviteCode);
        var serverB = new ServerWorkspacesViewModel(b.Main, b.Session, b.Settings);
        await serverB.RefreshCommand.ExecuteAsync(null);
        serverB.InviteCode = serverA.LastInviteCode;
        await serverB.RedeemCommand.ExecuteAsync(null);
        Assert.Equal(serverA.Selected.Id, serverB.Selected?.Id);
        Assert.Contains("Joined", serverB.Message);
        ServerWorkspacesViewModel.DefaultParent = Path.Combine(temp.Root, "b");
        stalls.Phase("clone");
        await serverB.OpenCommand.ExecuteAsync(null);
        Assert.Equal("", serverB.Message);
        var wsB = b.Main.Workspace!;
        Assert.StartsWith(temp.Root, wsB.Workspace.Root);
        await Until(() => wsB.HasRemote && !wsB.IsSyncing, "B's git");
        Assert.True(wsB.HasRemote);
        Assert.Equal(["A", "B"], wsB.Workspace.AllItems().OfType<RequestItem>().Select(r => r.Name).Order());

        // Realtime: both live, presence shows who views what.
        stalls.Phase("realtime");
        await Until(() => a.Main.Realtime?.Status == RealtimeStatus.Live && b.Main.Realtime?.Status == RealtimeStatus.Live, "realtime live");
        var reqA = Request(wsA, "A");
        var tabBA = OpenTab(wsB, "A");
        await Until(() => a.Main.Realtime!.ViewersOf(reqA.Id).Any(p => p.UserId == b.Session.Me!.Id), "presence of B on A");
        Assert.Equal("ED", a.Main.Realtime!.OnlineShown.Single().Initials);

        // A saves A: B's clean tab follows; B's dirty tab on B keeps the draft and gets the conflict bar.
        var tabBB = OpenTab(wsB, "B");
        tabBB.Url = "https://b-draft";
        stalls.Phase("realtime apply");
        var tabAA = OpenTab(wsA, "A");
        tabAA.Url = "https://a-saved";
        tabAA.Save();
        var tabAB = OpenTab(wsA, "B");
        tabAB.Url = "https://a-saved-b";
        tabAB.Save();
        await Until(() => tabBA.Url == "https://a-saved", "B's tab A to follow");
        Assert.False(tabBA.IsDirty);
        await Until(() => tabBB.Remote == RemoteState.Changed, "B's dirty tab B flagged");
        Assert.Equal("https://b-draft", tabBB.Url);
        Assert.True(tabBB.IsDirty);

        // Renames travel too.
        await wsA.RenameAsync(reqA, "A renamed");
        await Until(() => tabBA.Title == "A renamed", "rename reaching B");

        // Auto-commit (~2 s debounce), then the toolbar Sync pushes.
        await Until(async () => (await History(wsA)).Any(c => c.Message.Contains("- Rename A renamed", StringComparison.Ordinal)), "auto-commit", 10);
        stalls.Phase("sync");
        await wsA.SyncCommand.ExecuteAsync(null);
        Assert.StartsWith("Synced", wsA.SyncStatus);
        await wsB.SyncCommand.ExecuteAsync(null);
        Assert.StartsWith("Synced", wsB.SyncStatus);
        Assert.Equal(SyncState.Synced, b.Main.SyncState);

        // Without realtime (a teammate on another client pushing through git): B's next sync applies it to the open tabs.
        stalls.Phase("git pull apply");
        var other = await Clone(a, wsA, Path.Combine(temp.Root, "other"));
        var credentials = await a.Session.GitCredentialsAsync();
        await Task.Run(() =>
        {
            EditRequestFile(other.Root, "A renamed", r => r.Url = "https://from-git");
            EditRequestFile(other.Root, "B", r => r.Url = "https://from-git-b");
            other.CommitAll("Teammate edits", new GitAuthor("t", "t@x"));
            other.Sync(new GitAuthor("t", "t@x"), credentials);
        });
        await wsB.SyncCommand.ExecuteAsync(null);
        Assert.StartsWith("Synced", wsB.SyncStatus);
        Assert.Equal("https://from-git", tabBA.Url);
        Assert.False(tabBA.IsDirty);
        Assert.Equal("https://b-draft", tabBB.Url); // still the unsaved draft
        Assert.Equal(RemoteState.Changed, tabBB.Remote);
        Assert.Equal("https://from-git-b", Request(wsB, "B").Url);

        // Remote delete of an item with an open dirty tab keeps the edits.
        var tabAB2 = OpenTab(wsA, "B");
        tabBB.KeepMineCommand.Execute(null);
        await wsA.DeleteCoreAsync(Request(wsA, "B"));
        await Until(() => tabBB.Remote == RemoteState.Deleted, "B's tab marked deleted");
        Assert.Equal("https://b-draft", tabBB.Url);
        Assert.DoesNotContain(tabAB2, wsA.Tabs);

        stalls.AssertUnder(StallBudgetMs);
    });

    // ---- Conflicts ----

    [Fact]
    public Task Conflicting_edits_open_the_conflict_window_and_resolve_per_file() => Sta.Run(async () =>
    {
        await RequireServer();
        using var temp = new TempDir();
        await using var cleanup = new Cleanup();
        using var stalls = StallMeter.Start();
        using var restore = new Restore(() => Ui.ShowDialogOverride = null);
        var a = await SignedUp("merger");
        var ws = await Publish(a, temp.Create("a", out _));
        var other = await Clone(a, ws, Path.Combine(temp.Root, "other"));
        var author = new GitAuthor("Teammate", "t@x");

        // Teammate: edits A, deletes B, pushes.
        var credentials = await a.Session.GitCredentialsAsync();
        await Task.Run(() =>
        {
            EditRequestFile(other.Root, "A", r => r.Url = "https://theirs");
            File.Delete(RequestFile(other.Root, "B"));
            other.CommitAll("Teammate edits", author);
            other.Sync(author, credentials);
        });

        // Me: edits A and B (saved, auto-committed by the sync), and keeps an unsaved draft on A.
        var tabA = OpenTab(ws, "A");
        tabA.Url = "https://mine";
        tabA.Save();
        var tabB = OpenTab(ws, "B");
        tabB.Url = "https://mine-b";
        tabB.Save();

        // The toolbar Sync shows the conflict window (modal over the main window).
        // Warm-up (not measured): the window's and editors' first-use JIT. The budget is for every open after that.
        var warm = new SyncConflictWindow { DataContext = new SyncConflictViewModel(ws, a.Session, ["warm-up.json"]) { SelectedFile = "warm-up.json" } };
        warm.Show();
        await Sta.Idle(300);
        warm.Close();
        SyncConflictWindow? window = null;
        Ui.ShowDialogOverride = w =>
        {
            window = (SyncConflictWindow)w;
            var closed = new TaskCompletionSource<bool?>();
            w.Closed += (_, _) => closed.TrySetResult(null);
            w.Show();
            return closed.Task;
        };
        stalls.Phase("sync → conflict window");
        a.Main.SyncNowCommand.Execute(null);
        await Until(() => window is { IsVisible: true }, "conflict window");
        Assert.Equal(SyncState.Conflict, a.Main.SyncState); // not "Syncing…" while the window is open
        Assert.Equal("Conflicts", a.Main.SyncText);

        // "Later": the merge stays pending; the next Sync opens the window again.
        window!.Close();
        await Until(() => !ws.SyncCommand.IsRunning, "sync to end");
        Assert.Equal("2 conflicting file(s): Sync to resolve", ws.SyncStatus);
        Assert.Equal(SyncState.Conflict, a.Main.SyncState);
        tabA.Url = "https://draft-during-merge"; // an unsaved draft while the merge is pending
        window = null;
        a.Main.SyncNowCommand.Execute(null);
        await Until(() => window is { IsVisible: true }, "conflict window again");
        var vm = (SyncConflictViewModel)window!.DataContext!;
        Assert.Equal(["collections/C/F/A.req.json", "collections/C/F/B.req.json"], vm.Files.Order().Select(f => f.Replace('\\', '/')));

        stalls.Phase("conflict window");
        vm.SelectedFile = vm.Files.Single(f => f.Contains("A.req"));
        await Until(() => vm.Mine.Contains("https://mine") && vm.Theirs.Contains("https://theirs"), "both versions of A");
        await vm.TakeTheirsCommand.ExecuteAsync(null);
        Assert.EndsWith("B.req.json", vm.SelectedFile);
        await Until(() => vm.Theirs == "(deleted on the server)", "B deleted on their side");
        Assert.Contains("https://mine-b", vm.Mine);
        Assert.False(vm.CompleteMergeCommand.CanExecute(null));
        await vm.KeepMineCommand.ExecuteAsync(null);
        Assert.True(vm.CompleteMergeCommand.CanExecute(null));
        stalls.Phase("complete merge");
        await vm.CompleteMergeCommand.ExecuteAsync(null);
        Assert.Equal("", vm.Error);
        await Until(() => !ws.SyncCommand.IsRunning, "merge to finish");

        Assert.False(window!.IsVisible);
        Assert.StartsWith("Merged and synced", ws.SyncStatus);
        Assert.Equal("https://theirs", Request(ws, "A").Url);
        Assert.Equal("https://draft-during-merge", tabA.Url); // the draft survives the merge, flagged
        Assert.True(tabA.IsDirty);
        Assert.Equal(RemoteState.Changed, tabA.Remote);
        tabA.TakeRemoteCommand.Execute(null);
        Assert.Equal("https://theirs", tabA.Url);
        Assert.Equal("https://mine-b", Request(ws, "B").Url);
        Assert.Contains(tabB, ws.Tabs);

        // The server has the merge: the teammate pulls both resolutions.
        await Task.Run(() => other.Sync(author, credentials));
        Assert.Contains("https://theirs", File.ReadAllText(RequestFile(other.Root, "A")));
        Assert.Contains("https://mine-b", File.ReadAllText(RequestFile(other.Root, "B")));

        stalls.AssertUnder(StallBudgetMs, "sync → conflict window", "conflict window");
    });

    /// <summary>
    /// The conflict window's UI-thread work (no server needed): opening it, and each file selection (git reads run on the pool;
    /// the editors fill). Asserted warm (the cold first open is reported), rendering excluded: the app renders on its render
    /// thread, the headless platform on the UI thread.
    /// </summary>
    [Fact]
    public Task Conflict_window_ui_steps_stay_under_budget() => Sta.Run(async () =>
    {
        using var temp = new TempDir();
        var root = temp.Create("ws", out _);
        var ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
        var session = new ServerSession(new AppSettings { GitName = "t", GitEmail = "t@x" });
        await ws.AttachGitAsync(session);
        string[] files = [.. ws.Workspace.AllItems().OfType<RequestItem>().Select(r => Path.GetRelativePath(root, r.Path).Replace(Path.DirectorySeparatorChar, '/'))];
        // Per round: the longest open step and the longest selection step. Round 0 is cold (first-use JIT); the warm rounds'
        // median is asserted, so a GC or a busy machine in one round doesn't fail the test.
        List<(double Open, double Select)> rounds = [];
        for (var round = 0; round < 6; round++)
        {
            var vm = new SyncConflictViewModel(ws, session, files);
            var sw = Stopwatch.StartNew();
            var window = new SyncConflictWindow { DataContext = vm };
            window.Show();
            var open = Step(window, sw);
            var select = 0.0;
            foreach (var file in files.Append(files[0]))
            {
                sw.Restart();
                vm.SelectedFile = file;
                select = Math.Max(select, Step(window, sw));
                await Until(() => !vm.IsBusy, "file versions");
                sw.Restart();
                select = Math.Max(select, Step(window, sw)); // the versions arrive
            }
            Assert.Contains("\"url\"", vm.Mine);
            rounds.Add((open, select));
            window.Close();
            await Sta.Idle();
        }
        var warm = rounds.Skip(1).ToList();
        double Median(Func<(double Open, double Select), double> f) => warm.Select(f).Order().ElementAt(warm.Count / 2);
        var report = $"cold open {rounds[0].Open:0} ms, cold select {rounds[0].Select:0} ms, warm open {Median(r => r.Open):0} ms, warm select {Median(r => r.Select):0} ms (medians)";
        Console.WriteLine($"Conflict window UI steps: {report}");
        Assert.True(Median(r => r.Open) <= StallBudgetMs && Median(r => r.Select) <= StallBudgetMs, report);

        static double Step(Window window, Stopwatch sw)
        {
            // Each dispatcher job and layout pass is its own step; the longest counts.
            var longest = sw.Elapsed.TotalMilliseconds;
            for (var i = 0; i < 4; i++)
            {
                sw.Restart();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                longest = Math.Max(longest, sw.Elapsed.TotalMilliseconds);
            }
            return longest;
        }
    });

    // ---- Offline ----

    [Fact]
    public Task Offline_edits_keep_working_and_sync_recovers() => Sta.Run(async () =>
    {
        await RequireServer();
        using var temp = new TempDir();
        await using var cleanup = new Cleanup();
        using var stalls = StallMeter.Start();
        using var proxy = new TcpProxy(8080); // the "server" this client sees; stopping it is the server going away
        var a = await SignedUp("traveller", proxy.Url);
        var ws = await Publish(a, temp.Create("a", out _));
        await Until(() => a.Main.Realtime?.Status == RealtimeStatus.Live, "realtime live");

        proxy.Stop();
        stalls.Phase("offline edits");
        var tab = OpenTab(ws, "A");
        tab.Url = "https://offline";
        tab.Save();
        Assert.Equal("https://offline", Request(ws, "A").Url);
        await Until(async () => (await History(ws)).Any(c => c.Message.Contains('A')), "offline auto-commit", 10);
        stalls.Phase("offline sync");
        await ws.SyncCommand.ExecuteAsync(null);
        Assert.Equal(SyncState.Error, a.Main.SyncState);
        Assert.Equal("Sync failed", a.Main.SyncText);
        Assert.Equal("Sync failed: Server unreachable: working offline", ws.SyncStatus);
        Assert.StartsWith("Sync failed: Server unreachable", a.Main.SyncTip);
        Assert.False(a.Session.IsOnline);
        Assert.True(a.Session.IsSignedIn); // offline keeps the session
        await Until(() => a.Main.Realtime?.Status != RealtimeStatus.Live, "realtime offline", 40);

        proxy.Start();
        stalls.Phase("recover");
        await ws.SyncCommand.ExecuteAsync(null);
        Assert.StartsWith("Synced", ws.SyncStatus);
        Assert.Equal(SyncState.Synced, a.Main.SyncState);
        Assert.True(a.Session.IsOnline);
        var check = await Clone(a, ws, Path.Combine(temp.Root, "check"));
        Assert.Contains("https://offline", File.ReadAllText(RequestFile(check.Root, "A")));
        await Until(() => a.Main.Realtime?.Status == RealtimeStatus.Live, "realtime back", 40);

        stalls.AssertUnder(StallBudgetMs);
    });

    // ---- Secrets ----

    [Fact]
    public Task Secrets_and_current_values_never_reach_the_server() => Sta.Run(async () =>
    {
        await RequireServer();
        using var temp = new TempDir();
        await using var cleanup = new Cleanup();
        var a = await SignedUp("keeper");
        var b = await SignedUp("watcher");
        var ws = await Publish(a, temp.Create("a", out _));
        var serverA = new ServerWorkspacesViewModel(a.Main, a.Session, a.Settings);
        await serverA.RefreshCommand.ExecuteAsync(null);
        await serverA.CreateInviteCommand.ExecuteAsync(null);
        var serverB = new ServerWorkspacesViewModel(b.Main, b.Session, b.Settings) { InviteCode = serverA.LastInviteCode };
        await serverB.RedeemCommand.ExecuteAsync(null);
        ServerWorkspacesViewModel.DefaultParent = Path.Combine(temp.Root, "b");
        await serverB.OpenCommand.ExecuteAsync(null);
        var wsB = b.Main.Workspace!;
        await Until(() => a.Main.Realtime?.Status == RealtimeStatus.Live && b.Main.Realtime?.Status == RealtimeStatus.Live, "realtime live");

        ws.OpenEnvironments();
        var envs = (EnvironmentsTabViewModel)ws.SelectedTab!;
        envs.CreateCommand.Execute(null);
        var env = envs.Selected!;
        env.Variables.Add(new EnvVarViewModel { Key = "token", Value = "typed-secret-initial", Secret = true });
        env.Variables.Add(new EnvVarViewModel { Key = "host", Value = "shared-host", Current = "my-local-host" });
        envs.Save();
        await Until(() => wsB.Workspace.Environments.Any(e => e.Variables.Any(v => v.Key == "host")), "environment reaching B");
        await ws.SyncCommand.ExecuteAsync(null);
        Assert.StartsWith("Synced", ws.SyncStatus);

        var check = await Clone(a, ws, Path.Combine(temp.Root, "check"));
        var shared = string.Join("\n", Directory.EnumerateFiles(check.Root, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar)).Select(File.ReadAllText));
        Assert.Contains("shared-host", shared);
        Assert.DoesNotContain("typed-secret-initial", shared);
        Assert.DoesNotContain("my-local-host", shared);
        Assert.False(Directory.Exists(Path.Combine(check.Root, WorkspaceStore.LocalDir)));
        var bFiles = string.Join("\n", Directory.EnumerateFiles(Path.Combine(wsB.Workspace.Root, "environments")).Select(File.ReadAllText));
        Assert.DoesNotContain("typed-secret-initial", bFiles);
        Assert.Equal("typed-secret-initial", ws.State.CurrentValues(env.Model.Id)["token"]); // kept locally

    });

    // ---- Administration ----

    [Fact]
    public Task Admin_window_health_live_log_files_and_git_gc() => Sta.Run(async () =>
    {
        await RequireServer();
        using var temp = new TempDir();
        await using var cleanup = new Cleanup();
        using var stalls = StallMeter.Start();
        var owner = await SignedUp("owner");
        var ws = await Publish(owner, temp.Create("a", out _));
        var admin = await SignedIn(AdminEmail, AdminPassword);
        var vm = new ServerAdminViewModel(admin.Session);
        try
        {
            stalls.Phase("overview");
            await vm.RefreshCommand.ExecuteAsync(null);
            await Until(() => vm.HealthMetrics[0].Value != "…", "health");
            Assert.Equal("", vm.HealthState.Error);
            Assert.StartsWith("OK", vm.HealthMetrics[0].Value);

            stalls.Phase("logs");
            vm.Section = AdminSection.Logs;
            await Until(() => !vm.LogsState.IsBusy && vm.LiveText == "Live", "live log");
            vm.LogSearch = "git gc";
            await Until(() => !vm.LogsState.IsBusy && vm.LogEntries.All(e => e.Summary.Contains("git gc", StringComparison.OrdinalIgnoreCase)), "filtered log");

            stalls.Phase("gc");
            vm.Section = AdminSection.Workspaces;
            await Until(() => vm.Workspaces.Any(w => w.Name == ws.Workspace.Info.Name), "workspaces");
            vm.SelectedWorkspace = vm.Workspaces.First(w => w.Name == ws.Workspace.Info.Name);
            await Until(() => vm.HasRepo && !vm.RepoState.IsBusy, "repo info");
            Assert.Equal(1, vm.Repo!.Dto.BranchCount);
            await vm.RunGcCommand.ExecuteAsync(null);
            Assert.Equal("", vm.RepoState.Error);
            Assert.StartsWith("git gc done", vm.GcResult);
            Assert.Equal(0, vm.Repo!.Dto.LooseObjects);
            var id = vm.SelectedWorkspace!.Id.ToString();
            await Until(() => vm.LogEntries.Any(e => e.Summary.Contains(id)), "gc entry streamed live");

            stalls.Phase("files");
            vm.Section = AdminSection.Files;
            await Until(() => vm.FileEntries.Any(f => f.Name == "repos"), "data root");
            await vm.OpenEntryCommand.ExecuteAsync(vm.FileEntries.First(f => f.Name == "repos"));
            var repo = vm.FileEntries.First(f => f.Workspace == ws.Workspace.Info.Name);
            await vm.OpenEntryCommand.ExecuteAsync(repo);
            Assert.Equal(["Data", "repos", repo.Name], vm.Crumbs.Select(c => c.Name));
            vm.SelectedFile = vm.FileEntries.First(f => f.Name == "HEAD");
            await Until(() => vm.PreviewDocument is not null, "HEAD preview");
            Assert.Equal("ref: refs/heads/main\n", vm.PreviewDocument!.Text);
        }
        finally
        {
            vm.OnClosed();
        }
    });



    // ---- Users ----

    sealed record User(AppSettings Settings, ServerSession Session, MainViewModel Main);

    static User NewUser(AppSettings? settings = null, string url = Url)
    {
        settings ??= new AppSettings { ServerUrl = url, GitName = "Test", GitEmail = "test@localhost" };
        var session = new ServerSession(settings);
        var user = new User(settings, session, new MainViewModel(settings, session));
        Live.Add(user);
        return user;
    }

    static string NewEmail(string name) => $"{name}-{Guid.NewGuid():N}@collab.test";

    /// <summary>Through the sign-in dialog's view-model; returns its error text.</summary>
    static async Task<string> SignIn(ServerSession session, string email, string password, bool register = false, string? displayName = null, string? url = null)
    {
        var vm = new ServerSignInViewModel(session) { Email = email, Password = password, IsRegister = register, DisplayName = displayName ?? "" };
        if (url is not null) vm.ServerUrl = url;
        Assert.True(vm.SubmitCommand.CanExecute(null));
        await vm.SubmitCommand.ExecuteAsync(null);
        return vm.Error;
    }

    static async Task<User> SignedIn(string email, string password, string url = Url)
    {
        var user = NewUser(url: url);
        Assert.Equal("", await SignIn(user.Session, email, password, url: url));
        return user;
    }

    static async Task<User> SignedUp(string name, string url = Url)
    {
        await EnsureOpenRegistration();
        var user = NewUser(url: url);
        Assert.Equal("", await SignIn(user.Session, NewEmail(name), Password, register: true, displayName: char.ToUpperInvariant(name[0]) + name[1..] + " Doe", url: url));
        return user;
    }

    static async Task EnsureOpenRegistration()
    {
        using var http = new HttpClient { BaseAddress = new Uri(Url + "/") };
        var admin = new PostFreeClient(http);
        try { await admin.LoginAsync(AdminEmail, AdminPassword); }
        catch (HttpRequestException) { return; } // no admin: sign-up is open
        await admin.AdminSetSettingsAsync(new(RegistrationMode.Open));
    }

    static readonly List<User> Live = [];

    sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>Signs every user of the test out and closes their workspaces, also when the test fails.</summary>
    sealed class Cleanup : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            var users = Live.ToList();
            Live.Clear();
            await Close([.. users]);
        }
    }

    static async Task Close(params User[] users)
    {
        foreach (var u in users)
        {
            if (u.Main.Realtime is { } rt) await rt.DisposeAsync();
            if (u.Main.Workspace is { } ws) await ws.CloseAsync();
            u.Session.SignOut();
        }
    }

    // ---- Workspaces ----

    static async Task<WorkspaceViewModel> OpenLocal(User user, string root)
    {
        await user.Main.OpenRecentCommand.ExecuteAsync(root);
        var ws = user.Main.Workspace!;
        await Until(() => ws.Git is not null && !ws.IsSyncing, "git attach");
        await Task.Delay(100); // AttachGitAsync reads HasRemote right after setting Git
        return ws;
    }

    static async Task<WorkspaceViewModel> Publish(User user, string root)
    {
        var ws = await OpenLocal(user, root);
        var vm = new ServerWorkspacesViewModel(user.Main, user.Session, user.Settings);
        await vm.RefreshCommand.ExecuteAsync(null);
        await vm.PublishCurrentCommand.ExecuteAsync(null);
        Assert.StartsWith("Synced", ws.SyncStatus);
        return ws;
    }

    /// <summary>A second client of the same workspace, outside the app (plain git with the user's token).</summary>
    static async Task<GitSync> Clone(User user, WorkspaceViewModel ws, string path)
    {
        var id = user.Settings.ServerWorkspaces[Path.GetFullPath(ws.Workspace.Root)];
        var url = user.Session.Client!.GitUrl(id).ToString();
        var credentials = await user.Session.GitCredentialsAsync();
        return await Task.Run(() => GitSync.Clone(url, path, credentials));
    }

    static Task<IReadOnlyList<GitCommitInfo>> History(WorkspaceViewModel ws) => ws.RunGitAsync(g => g.History(max: 20));

    static RequestItem Request(WorkspaceViewModel ws, string name) => ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == name);

    static RequestTabViewModel OpenTab(WorkspaceViewModel ws, string name)
    {
        ws.Open(Request(ws, name));
        return (RequestTabViewModel)ws.SelectedTab!;
    }

    static string RequestFile(string root, string name) => Directory.EnumerateFiles(Path.Combine(root, "collections"), name + WorkspaceStore.RequestExt, SearchOption.AllDirectories).Single();

    static void EditRequestFile(string root, string name, Action<RequestItem> edit)
    {
        var store = new WorkspaceStore(root);
        var request = store.Load().AllItems().OfType<RequestItem>().Single(r => r.Name == name);
        edit(request);
        store.Save(request);
    }

    static Task Until(Func<bool> done, string what, int seconds = 20) => Until(() => Task.FromResult(done()), what, seconds);

    static async Task Until(Func<Task<bool>> done, string what, int seconds = 20)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!await done())
        {
            if (DateTime.UtcNow > end) Assert.Fail($"Timed out waiting for {what}");
            await Sta.Idle(25);
        }
    }

    sealed class TempDir : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "pf-collab", Guid.NewGuid().ToString("N")[..8]);

        /// <summary>A workspace with collection C, folder F and requests A and B.</summary>
        public string Create(string name, out string root)
        {
            root = Path.Combine(Root, name);
            var ws = WorkspaceStore.Create(root, "Collab " + Guid.NewGuid().ToString("N")[..6]);
            var store = new WorkspaceStore(root);
            var f = store.CreateFolder(store.CreateCollection(ws, "C"), "F");
            store.CreateRequest(f, "A");
            store.CreateRequest(f, "B");
            return root;
        }

        public void Dispose()
        {
            ServerWorkspacesViewModel.DefaultParent = Path.Combine(Root, "unused");
            try
            {
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // locks released late: temp dir
        }
    }

    /// <summary>
    /// Measures the UI thread: a probe posted every few ms at Input priority, its wait is the longest step in front of it.
    /// Per phase, so a failure names the step.
    /// </summary>
    sealed class StallMeter : IDisposable
    {
        readonly ConcurrentDictionary<string, double> _worst = new();
        readonly CancellationTokenSource _stop = new();
        volatile string _phase = "setup";

        public static StallMeter Start()
        {
            var meter = new StallMeter();
            var dispatcher = Dispatcher.UIThread;
            new Thread(() =>
            {
                var reached = new ManualResetEventSlim();
                while (!meter._stop.IsCancellationRequested)
                {
                    reached.Reset();
                    var phase = meter._phase;
                    var posted = Stopwatch.GetTimestamp();
                    dispatcher.Post(reached.Set, DispatcherPriority.Input);
                    try { reached.Wait(meter._stop.Token); }
                    catch (OperationCanceledException) { return; }
                    var ms = Stopwatch.GetElapsedTime(posted).TotalMilliseconds;
                    meter._worst.AddOrUpdate(phase, ms, (_, w) => Math.Max(w, ms));
                    Thread.Sleep(5);
                }
            }) { IsBackground = true, Name = "Stall meter" }.Start();
            return meter;
        }

        public void Phase(string name) => _phase = name;

        /// <param name="rendered">Phases with a window on screen: reported only, as the headless platform renders on the UI thread
        /// (the app renders on its render thread). <see cref="Conflict_window_ui_steps_stay_under_budget"/> measures those without rendering.</param>
        public void AssertUnder(double budgetMs, params string[] rendered)
        {
            var report = string.Join(", ", _worst.OrderBy(p => p.Key).Select(p => $"{p.Key} {p.Value:0} ms"));
            TestContext.Current.SendDiagnosticMessage($"UI worst step: {report}");
            Console.WriteLine($"UI worst step: {report}");
            var over = _worst.Where(p => p.Value > budgetMs && p.Key != "setup" && !rendered.Contains(p.Key)).ToList();
            Assert.True(over.Count == 0, $"UI thread stalled: {report}");
        }

        public void Dispose() => _stop.Cancel();
    }

    /// <summary>A localhost TCP forwarder: what the client calls "the server", so a test can take it away and bring it back.</summary>
    sealed class TcpProxy : IDisposable
    {
        readonly int _target;
        readonly int _port;
        TcpListener? _listener;
        readonly ConcurrentBag<TcpClient> _open = [];

        public TcpProxy(int target)
        {
            _target = target;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Start();
        }

        public string Url => $"http://127.0.0.1:{_port}";

        public void Start()
        {
            var listener = _listener = new TcpListener(IPAddress.Loopback, _port);
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(); }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
                    _ = Task.Run(() => PipeAsync(client));
                }
            });
        }

        async Task PipeAsync(TcpClient client)
        {
            using var server = new TcpClient();
            _open.Add(client);
            _open.Add(server);
            try
            {
                await server.ConnectAsync(IPAddress.Loopback, _target);
                var up = client.GetStream().CopyToAsync(server.GetStream());
                var down = server.GetStream().CopyToAsync(client.GetStream());
                await Task.WhenAny(up, down);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
            finally { client.Dispose(); }
        }

        /// <summary>Refuses new connections and drops the open ones.</summary>
        public void Stop()
        {
            _listener?.Stop();
            _listener = null;
            while (_open.TryTake(out var c)) c.Dispose();
        }

        public void Dispose() => Stop();
    }
}
