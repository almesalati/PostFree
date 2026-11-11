using System.Net.WebSockets;
using System.Text;
using PostFree.Core.Proxmox;
using PostFree.Core.Terminal;

namespace PostFree.Core.Tests;

/// <summary>
/// The Proxmox VE layer against a real server: skipped unless PF_PVE_URL, PF_PVE_USER and PF_PVE_PASSWORD are set. Read-only,
/// except with PF_PVE_MUTATE=1, and then only on a VM it creates itself (vmid 9900-9949, named pf-test-…) and deletes at the end.
/// Existing guests are only ever read.
/// </summary>
public sealed class ProxmoxLiveTests
{
    const int FirstTestId = 9900, LastTestId = 9949;
    const string TestPrefix = "pf-test-";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly string? Url = Environment.GetEnvironmentVariable("PF_PVE_URL"),
        User = Environment.GetEnvironmentVariable("PF_PVE_USER"),
        Password = Environment.GetEnvironmentVariable("PF_PVE_PASSWORD");

    static void SkipUnlessConfigured() =>
        Assert.SkipWhen(string.IsNullOrEmpty(Url) || string.IsNullOrEmpty(User) || string.IsNullOrEmpty(Password), "PF_PVE_URL / PF_PVE_USER / PF_PVE_PASSWORD not set.");

    /// <summary>Signs in, trusting the server's certificate on first use, as the pane does after asking.</summary>
    static async Task<PveClient> ConnectAsync()
    {
        var connection = new PveConnection { Url = Url!, User = User!, Auth = PveAuthKind.Password };
        var pve = new PveClient(PveTarget.From(connection, Password, s => s));
        try
        {
            await pve.VersionAsync(Ct);
            return pve;
        }
        catch (PveCertificateException ex)
        {
            pve.Dispose();
            Assert.False(ex.Changed);
            connection.Fingerprint = ex.Fingerprint;
            pve = new PveClient(PveTarget.From(connection, Password, s => s));
            await pve.VersionAsync(Ct);
            return pve;
        }
    }

    [Fact]
    public async Task Reads_inventory_metrics_and_guest_details()
    {
        SkipUnlessConfigured();
        using var pve = await ConnectAsync();

        Assert.NotEmpty((await pve.VersionAsync(Ct)).Version);
        var nodes = (await pve.ClusterStatusAsync(Ct)).Where(s => s.Type == "node").ToList();
        Assert.NotEmpty(nodes);
        var resources = await pve.ResourcesAsync(Ct);
        var node = resources.First(r => r.Type == "node" && r.Status == "online").Node!;
        Assert.Contains(resources, r => r.Type == "storage");
        Assert.NotEmpty(await pve.NodeMetricsAsync(node, PveTimeframe.Hour, Ct));
        Assert.NotEmpty(await pve.StoragesAsync(node, Ct));
        Assert.NotEmpty(await pve.NetworkAsync(node, Ct, "any_bridge"));
        await pve.ClusterTasksAsync(Ct);

        foreach (var guest in resources.Where(r => r.IsGuest && !r.IsTemplate).Take(3)) // reads only
        {
            var config = await pve.ConfigAsync(guest.Guest, Ct);
            Assert.NotNull(config.Digest);
            await pve.SnapshotsAsync(guest.Guest, Ct);
            Assert.NotEmpty(await pve.GuestMetricsAsync(guest.Guest, PveTimeframe.Hour, Ct));
        }
        if (resources.FirstOrDefault(r => r.VmId == 105 && r.Status == "running") is { } winsvr)
        {
            var os = (await pve.ConfigAsync(winsvr.Guest, Ct)).Os;
            var address = await pve.GuestAddressAsync(winsvr.Guest, Ct); // null when its agent isn't running
            TestContext.Current.SendDiagnosticMessage($"vmid 105: {os}, {address?.ToString() ?? "no agent address"}");
        }
        if (await pve.StoragesAsync(node, Ct, "backup") is [var backups, ..])
            await pve.ContentAsync(node, backups.Storage, "backup", Ct);
    }

    [Fact]
    public async Task Creates_drives_and_deletes_its_own_test_vm()
    {
        SkipUnlessConfigured();
        Assert.SkipUnless(Environment.GetEnvironmentVariable("PF_PVE_MUTATE") == "1", "PF_PVE_MUTATE=1 not set: read-only.");
        using var pve = await ConnectAsync();
        var node = (await pve.ResourcesAsync(Ct, "node")).First(r => r.Status == "online").Node!;
        var vmId = await FreeTestIdAsync(pve, FirstTestId);
        var name = TestPrefix + Guid.NewGuid().ToString("N")[..6];
        var vm = new PveGuest(node, PveGuestKind.Qemu, vmId);
        int? cloneId = null;
        try
        {
            // Diskless, no NIC: nothing on the owner's storage or network.
            Assert.True((await pve.WaitForTaskAsync(await pve.CreateVmAsync(new PveNewVm(node, vmId, name) { Cores = 1, MemoryMiB = 128, OsType = "other", Bridge = null }, Ct), Ct)).Succeeded);
            await AssertOursAsync(pve, vm);

            await pve.UpdateConfigAsync(vm, new PveConfigUpdate
            {
                Cores = 2, Description = "PostFree live test", Tags = "pf-test", OnBoot = false, Other = new Dictionary<string, string> { ["serial0"] = "socket" },
            }, Ct);
            var config = await pve.ConfigAsync(vm, Ct);
            Assert.Equal((name, 2, "socket"), (config.Name, config.Cores, config.All["serial0"]));

            // Snapshots while stopped.
            Assert.True((await pve.WaitForTaskAsync(await pve.CreateSnapshotAsync(vm, "pf1", "first", withRam: false, Ct), Ct)).Succeeded);
            await pve.SetSnapshotDescriptionAsync(vm, "pf1", "edited", Ct);
            Assert.Equal("edited", (await pve.SnapshotsAsync(vm, Ct)).Single(s => s.Name == "pf1").Description?.Trim());
            Assert.True((await pve.WaitForTaskAsync(await pve.RollbackSnapshotAsync(vm, "pf1", Ct), Ct)).Succeeded);
            Assert.True((await pve.WaitForTaskAsync(await pve.DeleteSnapshotAsync(vm, "pf1", Ct), Ct)).Succeeded);

            // Running: power, the VNC socket, the serial terminal.
            var start = await pve.PowerAsync(vm, PvePower.Start, Ct);
            Assert.True((await pve.WaitForTaskAsync(start, Ct)).Succeeded);
            Assert.NotEmpty(await pve.TaskLogAsync(start, 0, Ct));
            for (var i = 0; i < 30 && (await pve.ResourcesAsync(Ct, "vm")).Single(r => r.VmId == vmId).Status != "running"; i++)
                await Task.Delay(1000, Ct); // the resources are refreshed every few seconds
            Assert.Equal("running", (await pve.ResourcesAsync(Ct, "vm")).Single(r => r.VmId == vmId).Status);
            Assert.Empty(await pve.InterfacesAsync(vm, Ct)); // no agent

            var vnc = await pve.VncAsync(vm, Ct);
            using (var socket = new ClientWebSocket())
            {
                foreach (var (k, v) in vnc.Headers) socket.Options.SetRequestHeader(k, v);
                socket.Options.AddSubProtocol("binary");
                if (vnc.ValidateCertificate is { } check) socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => check(cert as System.Security.Cryptography.X509Certificates.X509Certificate2);
                await socket.ConnectAsync(vnc.WebSocketUri, Ct);
                var buffer = new byte[64];
                var r = await socket.ReceiveAsync(buffer, Ct);
                Assert.StartsWith("RFB 003.", Encoding.ASCII.GetString(buffer, 0, r.Count), StringComparison.Ordinal);
            }

            using (var serial = await pve.OpenTerminalAsync(PveTermTarget.Console(vm), new TerminalSize(80, 24), Ct))
            {
                serial.Write("\r"u8);
                serial.Resize(100, 30);
                Assert.False(serial.Completion.IsCompleted);
            }

            Assert.True((await pve.WaitForTaskAsync(await pve.PowerAsync(vm, PvePower.Suspend, Ct), Ct)).Succeeded);
            Assert.True((await pve.WaitForTaskAsync(await pve.PowerAsync(vm, PvePower.Resume, Ct), Ct)).Succeeded);
            Assert.True((await pve.WaitForTaskAsync(await pve.PowerAsync(vm, PvePower.Stop, Ct), Ct)).Succeeded);

            // A full clone of it, then gone again.
            cloneId = await FreeTestIdAsync(pve, vmId + 1);
            Assert.True((await pve.WaitForTaskAsync(await pve.CloneAsync(vm, cloneId.Value, name + "-clone", Ct), Ct)).Succeeded);
            await AssertOursAsync(pve, vm with { VmId = cloneId.Value });
        }
        finally
        {
            foreach (var id in new[] { cloneId, vmId }.OfType<int>()) await RemoveTestVmAsync(pve, vm with { VmId = id });
        }
        Assert.DoesNotContain(await pve.ResourcesAsync(Ct, "vm"), r => r.VmId == vmId || r.VmId == cloneId);
    }

    /// <summary>A free id in the test range: never one that holds a guest.</summary>
    static async Task<int> FreeTestIdAsync(PveClient pve, int from)
    {
        for (var id = from; id <= LastTestId; id++)
            if (await pve.IsFreeIdAsync(id, Ct)) return id;
        throw new InvalidOperationException($"No free test vmid in {from}-{LastTestId}.");
    }

    /// <summary>Refuses to go on with anything but a test VM this run could have made.</summary>
    static async Task AssertOursAsync(PveClient pve, PveGuest guest)
    {
        if (guest.VmId is < FirstTestId or > LastTestId) throw new InvalidOperationException($"vmid {guest.VmId} is outside the test range.");
        var name = (await pve.ConfigAsync(guest, Ct)).Name;
        if (name?.StartsWith(TestPrefix, StringComparison.Ordinal) != true) throw new InvalidOperationException($"vmid {guest.VmId} ({name}) isn't a test VM.");
    }

    static async Task RemoveTestVmAsync(PveClient pve, PveGuest guest)
    {
        var row = (await pve.ResourcesAsync(CancellationToken.None, "vm")).FirstOrDefault(r => r.VmId == guest.VmId);
        if (row is null) return;
        await AssertOursAsync(pve, guest);
        if (row.Status != "stopped") await pve.WaitForTaskAsync(await pve.PowerAsync(guest, PvePower.Stop, CancellationToken.None), CancellationToken.None);
        await pve.WaitForTaskAsync(await pve.DeleteGuestAsync(guest, CancellationToken.None), CancellationToken.None);
    }
}
