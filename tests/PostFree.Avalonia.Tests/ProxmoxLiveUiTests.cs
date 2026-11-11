using FluentAvalonia.UI.Controls;
using PostFree.Core.Proxmox;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The Proxmox pane against a real server (PF_PVE_URL, PF_PVE_USER, PF_PVE_PASSWORD; skipped without them). Read-only on the
/// server: it polls, opens a guest's and a node's details (every section) and syncs the guests into the workspace's hosts. It never
/// powers, configures, snapshots, backs up or deletes anything.
/// </summary>
[Collection(nameof(DatabasesTests))]
public sealed class ProxmoxLiveUiTests
{
    static readonly string? Url = Environment.GetEnvironmentVariable("PF_PVE_URL"),
        User = Environment.GetEnvironmentVariable("PF_PVE_USER"),
        Password = Environment.GetEnvironmentVariable("PF_PVE_PASSWORD");

    [Fact]
    public Task Pane_details_and_hosts_sync_read_a_real_cluster() => Sta.Run(async () =>
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Url) || string.IsNullOrEmpty(User) || string.IsNullOrEmpty(Password), "PF_PVE_URL / PF_PVE_USER / PF_PVE_PASSWORD not set.");
        var root = Path.Combine(Path.GetTempPath(), "pf-pve-live-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Live");
        var store = new WorkspaceStore(root);
        store.Save(new PveConnection { Name = "live", Url = Url!, User = User!, Auth = PveAuthKind.Password });
        var (window, _, ws) = await Open(root);
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary); // trust the self-signed certificate
        Ui.NotifyOverride = (_, _, _) => { };
        try
        {
            var pve = ws.Proxmox;
            await pve.WhenIdle;
            var c = pve.Connections.Single();
            pve.SetSecret(c, Password);
            var s = pve.Session(c.Id)!;
            await pve.PollAsync(s); // the certificate prompt pins the fingerprint and saves the connection
            await pve.WhenIdle;
            await pve.PollAsync(s);
            Assert.Null(s.Error);
            Assert.NotNull(pve.Connections.Single().Fingerprint);
            var node = Assert.Single(pve.Rows, r => r.IsNode && r.IsRunning);
            var guest = pve.Rows.First(r => r is { IsGuest: true, IsTemplate: false });
            TestContext.Current.TestOutputHelper?.WriteLine($"{pve.Rows.Count} rows; first guest {guest.Name} ({guest.VmId}) {guest.Status} {guest.Detail}");

            pve.OpenDetails(guest);
            var tab = Assert.IsType<PveGuestTabViewModel>(ws.SelectedTab);
            foreach (var section in new[] { PveGuestTabViewModel.SummaryTab, PveGuestTabViewModel.MetricsTab, PveGuestTabViewModel.SnapshotsTab, PveGuestTabViewModel.BackupsTab, PveGuestTabViewModel.GuestTasksTab })
            {
                tab.SubTab = section;
                await tab.RefreshCommand.ExecuteAsync(null);
                Assert.Null(tab.Error);
            }
            Assert.Contains(tab.Facts, f => f.Label == "OS type");
            Assert.Equal(4, tab.Charts.Count);
            Assert.NotEmpty(tab.Charts[0].Lines[0].Values);

            pve.OpenDetails(node);
            var nodeTab = Assert.IsType<PveNodeTabViewModel>(ws.SelectedTab);
            foreach (var section in new[] { PveNodeTabViewModel.SummaryTab, PveNodeTabViewModel.StorageTab, PveNodeTabViewModel.NetworkTab, PveNodeTabViewModel.NodeTasksTab })
            {
                nodeTab.SubTab = section;
                await nodeTab.RefreshCommand.ExecuteAsync(null);
                Assert.Null(nodeTab.Error);
            }
            Assert.NotEmpty(nodeTab.Storages);
            Assert.NotEmpty(nodeTab.Networks);

            // Into the workspace's hosts (reads each guest's config and address on the server).
            await pve.SyncAllGuestsCommand.ExecuteAsync(pve.Rows.Single(r => r.IsConnection));
            await ws.Hosts.WhenIdle;
            var synced = ws.Hosts.Tree.AllHosts().Where(h => h.Source?.StartsWith("pve:", StringComparison.Ordinal) == true).ToList();
            Assert.Equal(s.Guests.Count(g => !g.IsTemplate), synced.Count);
            TestContext.Current.TestOutputHelper?.WriteLine($"synced {synced.Count} hosts, {synced.Count(h => h.Address != h.Name)} with an address");
        }
        finally
        {
            (Ui.ContentDialogOverride, Ui.NotifyOverride) = (null, null);
            Close(window, root);
        }
    });
}
