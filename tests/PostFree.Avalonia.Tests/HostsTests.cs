using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(HostsTests), DisableParallelization = true)]
public sealed class HostsTestsCollection;

/// <summary>
/// The Remote hosts pane end to end, without an SSH server: the pane shows folders and hosts from hosts/, the search is fuzzy, chips
/// filter by environment and label, favourites and recents get their sections, the reachability dot follows a TCP check, bulk
/// edits rewrite the files, the host dialog saves without its password, and registered host actions are what double-click runs.
/// </summary>
/// <remarks>Runs alone: it sets the static AppSettings.Current, Ui overrides and shows main windows.</remarks>
[Collection(nameof(HostsTests))]
public sealed class HostsTests
{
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

    [Fact]
    public Task Pane_organizes_filters_checks_and_edits_hosts() => Sta.Run(async () =>
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var openPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var root = Path.Combine(Path.GetTempPath(), "pf-hosts-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Hosts");
        var store = new WorkspaceStore(root);
        var prod = new HostGroup { Name = "Production" };
        store.Save(prod, store.HostsPath);
        var bastion = new HostModel { Name = "bastion", Address = "127.0.0.1", Port = openPort, Labels = ["edge"], Environment = "prod" };
        var web = new HostModel { Name = "web-frontend", Address = "10.255.255.1", User = "deploy", Labels = ["web", "nginx"], Environment = "prod", JumpHosts = [bastion.Id] };
        var dev = new HostModel { Name = "devbox", Address = "127.0.0.1", Port = 1, Labels = ["web"], Environment = "dev" };
        store.Save(bastion, prod.Path);
        store.Save(web, prod.Path);
        store.Save(dev, store.HostsPath);

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1400, Height = 900 };
        window.Show();
        await Settle();
        try
        {
            await main.OpenRecentCommand.ExecuteAsync(root);
            var hosts = main.Workspace!.Hosts;
            await hosts.WhenIdle;
            HostsPaneView? Shown() => window.GetVisualDescendants().OfType<HostsPaneView>().SingleOrDefault(v => v.IsEffectivelyVisible);
            for (var i = 0; i < 2 && Shown() is null; i++) // the layout outlives a window: toggling hides a pane an earlier test left showing
            {
                main.TogglePanelCommand.Execute(MainViewModel.HostsPanel);
                await Settle(6);
            }
            var pane = Assert.IsType<HostsPaneView>(Shown());
            await Settle(6); // already showing from an earlier test, the loop above didn't wait for the new rows
            Assert.False(hosts.IsEmpty);
            Assert.Equal(["Production", "bastion", "web-frontend", "devbox"], hosts.Rows.Select(r => r.Name));
            Assert.Equal(["prod", "dev", "edge", "nginx", "web"], hosts.Chips.Select(c => c.Name));
            var webRow = hosts.Rows.Single(r => r.Name == "web-frontend");
            Assert.Equal(["web", "nginx"], webRow.Labels.Select(l => l.Name));
            Assert.All(webRow.Labels, l => Assert.Matches("^ChartSeries[1-8]Brush$", l.Brush));
            Assert.Equal("SystemFillColorCriticalBrush", webRow.Environment!.Brush);
            Assert.Contains(pane.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "web-frontend");

            // Reachability: checked when the pane shows; behind a jump host is not probed.
            await Until(() => hosts.Rows.Single(r => r.Name == "bastion").Reach == ReachState.Up && hosts.Rows.Single(r => r.Name == "devbox").Reach == ReachState.Down, "the reachability checks");
            Assert.Equal(ReachState.ViaJump, webRow.Reach);
            Assert.Equal("SystemFillColorSuccessBrush", hosts.Rows.Single(r => r.Name == "bastion").ReachBrush);

            // Fuzzy search (a scattered match), then chips: environment AND label.
            hosts.Filter = "wfr";
            await Until(() => hosts.Rows.Count == 2, "the fuzzy search");
            Assert.Equal(["Production", "web-frontend"], hosts.Rows.Select(r => r.Name));
            hosts.Filter = "";
            await Until(() => hosts.Rows.Count == 4, "the cleared search");
            hosts.ToggleChipCommand.Execute(hosts.Chips.Single(c => c.Name == "web"));
            Assert.Equal(["Production", "web-frontend", "devbox"], hosts.Rows.Select(r => r.Name));
            hosts.ToggleChipCommand.Execute(hosts.Chips.Single(c => c.Name == "dev"));
            Assert.Equal(["devbox"], hosts.Rows.Select(r => r.Name));
            hosts.ClearFiltersCommand.Execute(null);
            Assert.Equal(4, hosts.Rows.Count);

            // Favourites and recents: local state only, a section each.
            hosts.ToggleFavoriteCommand.Execute(hosts.Rows.Single(r => r.Name == "devbox"));
            hosts.MarkUsed(web);
            Assert.Equal(["Favourites", "devbox", "Recent", "web-frontend", "Production"], hosts.Rows.Take(5).Select(r => r.Name));
            Assert.True(hosts.Rows.First(r => r.Name == "devbox").IsFavorite);
            Assert.DoesNotContain("favorite", File.ReadAllText(dev.Path), StringComparison.OrdinalIgnoreCase);

            // Bulk edit: label and move the selection.
            hosts.Selection = [.. hosts.Rows.Where(r => r.Host is { } h && (h.Name == "devbox" || h.Name == "bastion") && r.Section is null)];
            await hosts.UpdateHostsAsync(hosts.SelectedHosts(), h => h.Labels.Add("bulk"), "bulk");
            Assert.All(hosts.Hosts.Where(h => h.Name is "devbox" or "bastion"), h => Assert.Contains("bulk", h.Labels));
            Assert.Contains("\"bulk\"", File.ReadAllText(hosts.Hosts.Single(h => h.Name == "devbox").Path));
            await hosts.MoveToCommand.ExecuteAsync(hosts.Tree.Root.Groups[0]);
            await hosts.WhenIdle;
            Assert.All(hosts.Hosts, h => Assert.Equal("Production", h.Group?.Name));
            Assert.Equal(["web-frontend"], hosts.Hosts.Where(h => h.JumpHosts.Count > 0).Select(h => h.Name)); // ids survive the move

            // The host dialog: fields, test connection refused, save keeps the password out of the file.
            Ui.ShowDialogOverride = async w =>
            {
                var form = Assert.IsType<HostDialogViewModel>(w.DataContext);
                w.Show();
                await Settle();
                Assert.NotEmpty(w.GetVisualDescendants().OfType<TextBox>());
                (form.Name, form.Address, form.Port, form.User, form.Password, form.Labels) = ("db1", "127.0.0.1", "1", "root", "s3cret-ssh", "db, sql");
                form.AddTunnelCommand.Execute(null);
                (form.Tunnels[0].BindPort, form.Tunnels[0].TargetPort) = ("5433", "5432");
                await form.TestCommand.ExecuteAsync(null);
                Assert.True(form.TestFailed, form.TestResult);
                form.Name = "devbox";
                Assert.False(form.Validate()); // names are unique
                form.Name = "db1";
                w.Close();
                return form.Validate() ? true : throw new InvalidOperationException(form.Error);
            };
            await hosts.NewHostCommand.ExecuteAsync(null);
            Ui.ShowDialogOverride = null;
            await hosts.WhenIdle;
            var db = hosts.Hosts.Single(h => h.Name == "db1");
            Assert.Equal((1, "root", 5433, 5432), (db.Port, db.User, db.Tunnels[0].BindPort, db.Tunnels[0].TargetPort));
            Assert.DoesNotContain("s3cret-ssh", File.ReadAllText(db.Path));
            Assert.Equal("s3cret-ssh", hosts.Password(db));

            // A starting tunnel that can't connect fails in the Tunnels section, and stops.
            await hosts.StartTunnelAsync(db, db.Tunnels[0]);
            var failed = Assert.Single(hosts.Tunnels);
            Assert.True(failed.IsFailed, failed.Status);
            hosts.StopCommand.Execute(failed);
            Assert.False(hosts.HasTunnels);

            // One whose connection drops comes back by itself, however often it takes; a refused sign-in ends it.
            var (opens, stopped, down) = (0, 0, 2);
            Exception? refuse = null;
            Action<Exception>? drop = null, note = null;
            hosts.ReconnectDelay = TimeSpan.FromMilliseconds(5);
            hosts.OpenTunnel = (_, _, lost, noted, _) =>
            {
                opens++;
                if (refuse is not null) throw refuse;
                if (opens > 1 && down-- > 0) throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
                (drop, note) = (lost, noted);
                return Task.FromResult<(IDisposable, int)>((new Stopper(() => Interlocked.Increment(ref stopped)), 5433));
            };
            async Task Eventually(Func<bool> done)
            {
                for (var i = 0; i < 400 && !done(); i++) await Task.Delay(10);
                Assert.True(done());
            }
            await hosts.StartTunnelAsync(db, db.Tunnels[0]);
            var kept = Assert.Single(hosts.Tunnels);
            note!(new IOException("target refused"));
            await Settle();
            Assert.True(kept.IsRunning);
            Assert.EndsWith("last connection failed: target refused", kept.Status, StringComparison.Ordinal);
            var first = drop!;
            first(new IOException("gone"));
            first(new IOException("gone")); // told twice: one reconnect
            await Eventually(() => opens == 4 && kept.IsRunning);
            Assert.Equal((1, "127.0.0.1:5433 → 127.0.0.1:5432"), (stopped, kept.Status));
            refuse = new Renci.SshNet.Common.SshAuthenticationException("no");
            drop!(new IOException("gone"));
            await Eventually(() => kept.IsFailed);
            Assert.Equal(5, opens);
            hosts.StopCommand.Execute(kept);

            // A passphrase prompt dismissed while reconnecting ends it too, rather than asking again and again.
            refuse = null;
            await hosts.StartTunnelAsync(db, db.Tunnels[0]);
            refuse = new Renci.SshNet.Common.SshPassPhraseNullOrEmptyException("locked");
            drop!(new IOException("gone"));
            await Eventually(() => hosts.Tunnels[0].IsFailed);
            Assert.Equal(7, opens);
            hosts.StopCommand.Execute(hosts.Tunnels[0]);

            // Stopped while it waits to reconnect: it stays stopped.
            (refuse, hosts.ReconnectDelay) = (null, TimeSpan.FromMilliseconds(100));
            await hosts.StartTunnelAsync(db, db.Tunnels[0]);
            drop!(new IOException("gone"));
            await Eventually(() => hosts.Tunnels[0].Status.Contains("Reconnecting", StringComparison.Ordinal));
            hosts.StopCommand.Execute(hosts.Tunnels[0]);
            await Task.Delay(250);
            Assert.Equal((8, false), (opens, hosts.HasTunnels));

            // A registered action is what double-click / Enter runs, and its menu entry's icon exists.
            HostModel? opened = null;
            var action = new HostAction(HostActions.Terminal, "Open terminal", "WindowConsole", h => h.Protocols.Ssh, (_, h) => { opened = h; return Task.CompletedTask; });
            HostActions.Register(action);
            try
            {
                await hosts.ActivateCommand.ExecuteAsync(hosts.Rows.First(r => r.Host?.Name == "db1"));
                Assert.Equal("db1", opened?.Name);
                Assert.Equal("db1", hosts.Rows.First(r => r.Section == "recent" && r.Host is not null).Name);
                Assert.True(Enum.TryParse<Symbol>(action.Icon, out _));
            }
            finally { HostActions.Unregister(HostActions.Terminal); }
            foreach (var icon in hosts.Rows.Select(r => r.Icon).Distinct()) Assert.True(Enum.TryParse<Symbol>(icon, out _), icon);
        }
        finally
        {
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            try { window.Close(); }
            finally { (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null); }
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    sealed class Stopper(Action stop) : IDisposable
    {
        public void Dispose() => stop();
    }
}
