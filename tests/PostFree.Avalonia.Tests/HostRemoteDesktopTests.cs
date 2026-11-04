using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Rdp;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using RdpSettings = PostFree.Core.Rdp.RdpSettings;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Remote desktop from saved hosts, without an RDP server: the host dialog's remote desktop section (password to local state,
/// display options to the host file, no SSH fields for a remote-desktop-only host), the host actions, and a host behind a jump host
/// connecting through a (fake) tunnel that stops when the session tab closes. Also "Run playbook on these hosts".
/// </summary>
[Collection(nameof(HostsTests))]
public sealed class HostRemoteDesktopTests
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
    }

    sealed class FakeTunnel : IDisposable
    {
        public int Disposed;
        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    [Fact]
    public Task Dialog_rdp_section_actions_and_the_jump_host_tunnel() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-hosts-rdp-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Hosts");
        var store = new WorkspaceStore(root);
        var bastion = new HostModel { Name = "bastion", Address = "bastion.example.com", User = "ops" };
        var linux = new HostModel { Name = "web1", Address = "10.0.0.5", Os = HostOs.Linux };
        store.Save(bastion, store.HostsPath);
        store.Save(linux, store.HostsPath);

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        HostsViewModel.RegisterRemoteDesktop();
        try
        {
            await main.OpenRecentCommand.ExecuteAsync(root);
            var ws = main.Workspace!;
            var hosts = ws.Hosts;
            await hosts.WhenIdle;

            // The dialog: a Windows box reached only by remote desktop, behind the bastion.
            Ui.ShowDialogOverride = async w =>
            {
                var form = Assert.IsType<HostDialogViewModel>(w.DataContext);
                w.Show();
                await Settle();
                Assert.False(form.ShowProtocols);
                (form.Name, form.Address, form.Auth) = ("win1", "10.0.0.9", SshAuthKind.PrivateKey); // no key file: only checked with SSH on
                form.JumpToAdd = form.JumpChoices.Single(j => j.Host.Name == "bastion");
                form.AddJumpCommand.Execute(null);
                form.SelectedOs = form.OsChoices.Single(o => o.Value == HostOs.Windows);
                Assert.False(form.Validate());
                form.Ssh = false;
                Assert.False(form.Validate()); // neither protocol
                form.Rdp = true;
                w.GetVisualDescendants().OfType<Expander>().Single(e => AutomationName(e) == "Protocols").IsExpanded = true;
                await Settle();
                Assert.Contains(w.GetVisualDescendants().OfType<TextBox>(), t => t.IsEffectivelyVisible && AutomationName(t) == "RDP password");
                Assert.DoesNotContain(w.GetVisualDescendants().OfType<TextBox>(), t => t.IsEffectivelyVisible && AutomationName(t) is "SSH port" or "User" or "Password");
                Assert.Contains("Full screen, all monitors", form.RdpDisplays);
                (form.RdpUser, form.RdpDomain, form.RdpPassword, form.RdpDisplay, form.RdpDrives) = ("admin", "CORP", "rdp-s3cret", "1600 × 900", true);
                await form.TestCommand.ExecuteAsync(null);
                Assert.Contains("jump host", form.TestResult, StringComparison.Ordinal);
                w.Close();
                return form.Validate() ? true : throw new InvalidOperationException(form.Error);
            };
            await hosts.NewHostCommand.ExecuteAsync(null);
            await hosts.WhenIdle;
            var win = hosts.Hosts.Single(h => h.Name == "win1");
            var text = File.ReadAllText(win.Path);
            Assert.DoesNotContain("rdp-s3cret", text, StringComparison.Ordinal);
            Assert.Contains("\"display\": \"Fixed\"", text, StringComparison.Ordinal);
            Assert.Equal("rdp-s3cret", hosts.Secret(win, HostsViewModel.RdpPasswordKey));
            Assert.Equal(new RdpSettings { Host = "10.0.0.9", User = "admin", Domain = "CORP", Display = RdpDisplay.Fixed, Width = 1600, Height = 900, Drives = true },
                RdpHost.Settings(win));

            // Editing it again shows what was saved, with the section open.
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<HostDialogViewModel>(w.DataContext);
                Assert.True(form.ShowProtocols);
                Assert.Equal(("rdp-s3cret", "1600 × 900", false), (form.RdpPassword, form.RdpDisplay, form.RdpPasswordChanged));
                return Task.FromResult<bool?>(false);
            };
            await hosts.EditHostAsync(win, null);

            // Actions: remote desktop for hosts with an rdp entry; "Enable remote desktop" only for Windows hosts without one.
            Assert.Contains(HostActions.For(win), a => a.Id == HostActions.RemoteDesktop);
            Assert.DoesNotContain(HostActions.For(linux), a => a.Id == HostActions.RemoteDesktop || a.Id == "rdp-enable");

            // Behind a jump host: a tunnel from a local port through the bastion to win1:3389, the session at 127.0.0.1:<port>.
            var tunnel = new FakeTunnel();
            (SshTarget Via, HostTunnel Spec)? started = null;
            hosts.StartRdpTunnel = (via, spec, _) =>
            {
                started = (via, spec);
                return Task.FromResult<(IDisposable, int)>((tunnel, 50123));
            };
            var action = HostActions.For(win).Single(a => a.Id == HostActions.RemoteDesktop);
            await hosts.RunActionAsync(action, win);
            Assert.Equal(("bastion", "10.0.0.9", 3389), (started!.Value.Via.Name, started.Value.Spec.TargetHost, started.Value.Spec.TargetPort));
            var active = Assert.Single(hosts.Tunnels);
            Assert.True(active.IsRunning, active.Status);
            Assert.Contains(":50123 → 10.0.0.9:3389", active.Status, StringComparison.Ordinal);
            if (OperatingSystem.IsWindows())
            {
                var tab = Assert.IsType<RdpTabViewModel>(ws.SelectedTab);
                Assert.Equal(("127.0.0.1", 50123, "admin", "win1"), (tab.Settings.Host, tab.Settings.Port, tab.Settings.User, tab.Title));
                Assert.Empty(ws.RecentRdp()); // the tunnel's address isn't a recent target
                ws.Tabs.Remove(tab);
                await Until(() => tunnel.Disposed == 1, "the tunnel to stop with the tab");
                Assert.Empty(hosts.Tunnels);
            }
            else hosts.StopTunnel(active);

            // A host without a saved password is asked once; "remember" keeps it.
            hosts.SetSecret(win.Id, HostsViewModel.RdpPasswordKey, null);
            hosts.StartRdpTunnel = (_, _, _) => Task.FromResult<(IDisposable, int)>((new FakeTunnel(), 50124));
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                form["Password"].Value = "typed-pw";
                form["Remember the password"].IsChecked = true;
                return Task.FromResult<bool?>(true);
            };
            await hosts.RunActionAsync(action, win);
            Assert.Equal("typed-pw", hosts.Secret(win, HostsViewModel.RdpPasswordKey));

            // Run playbook on these hosts: a run tab on the saved hosts, limited to the selection.
            hosts.Selection = [.. hosts.Rows.Where(r => r.Host is { Name: "web1" or "bastion" })];
            hosts.RunPlaybookCommand.Execute(null);
            var run = Assert.IsType<AnsibleRunTabViewModel>(ws.SelectedTab);
            Assert.Equal(AnsibleRunTabViewModel.SavedHosts, run.Inventory);
            Assert.Equal(["bastion", "web1"], run.Limit.Split(',').Order(StringComparer.Ordinal));
            run.Playbook = "site.yml";
            Assert.Equal("ansible-playbook site.yml --limit bastion,web1 -i @saved-hosts", run.CommandLine);
            Assert.Contains(run.ControlHosts, h => h.Name == "bastion");
            Assert.DoesNotContain(run.ControlHosts, h => h.Name == "win1");
        }
        finally
        {
            Ui.ShowDialogOverride = null;
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            if (main.Workspace is { } open) await open.CloseAsync();
            Ui.ContentDialogOverride = null;
            HostActions.Unregister(HostActions.RemoteDesktop);
            HostActions.Unregister("rdp-enable");
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    static string? AutomationName(Control c) => Avalonia.Automation.AutomationProperties.GetName(c);
}
