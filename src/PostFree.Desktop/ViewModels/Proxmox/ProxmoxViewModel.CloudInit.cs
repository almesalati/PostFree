using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Cloud-init: the shared form fields (user, password, SSH keys, addresses per NIC, DNS, upgrade), quick deploy from a template
/// (clone, configure, grow the disk, start) and a new template from a cloud image (Proxmox downloads it, imports it, templates it).
/// </summary>
public sealed partial class ProxmoxViewModel
{
    // ---- Cloud-init form fields ----

    internal const string CiPasswordLabel = "Password";
    const string CiUser = "User", CiPassword = CiPasswordLabel, CiKeys = "SSH public keys", CiDns = "DNS servers", CiDomain = "Search domain", CiUpgrade = "Upgrade packages on first boot";
    static string CiIp(int nic) => $"IPv4 (net{nic})";
    static string CiGw(int nic) => $"Gateway (net{nic})";
    static string CiIp6(int nic) => $"IPv6 (net{nic})";

    /// <summary>The cloud-init fields, filled from <paramref name="c"/> (null: a new guest, DHCP); <paramref name="keys"/> when it has none.</summary>
    internal static IEnumerable<BrokerField> CloudInitFields(PveCloudInitSettings? c, string keys, IReadOnlyList<int> nics, string? user = null)
    {
        yield return BrokerField.Text(CiUser, c?.User ?? user ?? "", "debian", "Blank: the image's default user");
        yield return BrokerField.Password(CiPassword, "", c?.HasPassword == true ? "Set: blank keeps it. Sent to Proxmox once, kept nowhere here" : "Optional: sent to Proxmox once, kept nowhere here");
        yield return BrokerField.Multiline(CiKeys, c is { SshKeys.Length: > 0 } ? c.SshKeys : keys, "ssh-ed25519 AAAA… me@pc", "One per line; filled from ~/.ssh/*.pub when it has none");
        foreach (var nic in nics)
        {
            var ip = c?.IpConfigs.GetValueOrDefault(nic) ?? (c is null ? PveIpConfig.Dhcp : null);
            yield return BrokerField.Text(CiIp(nic), ip?.Ip ?? "", "dhcp, or 192.168.1.50/24", "Blank: not configured");
            yield return BrokerField.Text(CiGw(nic), ip?.Gateway ?? "", "192.168.1.1", "With a static address");
            yield return BrokerField.Text(CiIp6(nic), ip?.Ip6 ?? "", "auto, dhcp, or 2001:db8::5/64", "Blank: none");
        }
        yield return BrokerField.Text(CiDns, c?.Nameserver ?? "", "1.1.1.1 9.9.9.9", "Separated by spaces; blank: the node's");
        yield return BrokerField.Text(CiDomain, c?.SearchDomain ?? "", "lan", "Blank: the node's");
        yield return BrokerField.Check(CiUpgrade, c?.Upgrade ?? true);
    }

    internal static string? CheckCloudInit(BrokerFormViewModel f, IReadOnlyList<int> nics)
    {
        foreach (var nic in nics)
        {
            if (!PveIpConfig.IsValid(f.Value(CiIp(nic)), v6: false)) return $"{CiIp(nic)}: dhcp, or an address with its prefix (192.168.1.50/24).";
            if (!PveIpConfig.IsValidGateway(f.Value(CiGw(nic)), v6: false)) return $"{CiGw(nic)}: an IPv4 address.";
            if (!PveIpConfig.IsValid(f.Value(CiIp6(nic)), v6: true)) return $"{CiIp6(nic)}: auto, dhcp, or an address with its prefix.";
        }
        return f.Value(CiKeys).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(k => !(k.StartsWith("ssh-", StringComparison.Ordinal) || k.StartsWith("ecdsa-", StringComparison.Ordinal) || k.StartsWith("sk-", StringComparison.Ordinal))) is { } bad
            ? $"Not an OpenSSH public key: {(bad.Length > 30 ? bad[..30] + "…" : bad)}"
            : null;
    }

    /// <summary>What the form changes against <paramref name="c"/> (null: everything filled in).</summary>
    internal static PveCloudInitUpdate CloudInitUpdate(BrokerFormViewModel f, PveCloudInitSettings? c, IReadOnlyList<int> nics)
    {
        string? Changed(string label, string? was) => f.Value(label).Trim() is var v && v == (was ?? "") ? null : v;
        Dictionary<int, PveIpConfig?> ips = [];
        foreach (var nic in nics)
        {
            var was = c?.IpConfigs.GetValueOrDefault(nic);
            var ip = new PveIpConfig(Blank(f.Value(CiIp(nic))), Blank(f.Value(CiGw(nic))), Blank(f.Value(CiIp6(nic))), was?.Gateway6);
            var now = ip.ToString().Length == 0 ? null : ip;
            if (now?.ToString() != was?.ToString()) ips[nic] = now;
        }
        var keys = string.Join('\n', f.Value(CiKeys).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return new()
        {
            User = Changed(CiUser, c?.User),
            Password = f.Value(CiPassword) is { Length: > 0 } pw ? pw : null,
            SshKeys = keys == (c?.SshKeys ?? "") ? null : keys,
            IpConfigs = ips,
            Nameserver = Changed(CiDns, c?.Nameserver),
            SearchDomain = Changed(CiDomain, c?.SearchDomain),
            Upgrade = f.Checked(CiUpgrade) is var up && c is not null && up == c.Upgrade ? null : up,
        };
    }

    static string? Blank(string text) => text.Trim() is { Length: > 0 } t ? t : null;

    /// <summary>~/.ssh/*.pub, read off the UI thread.</summary>
    static Task<string> LocalKeysAsync() => Task.Run(LocalSshKeys.Read);

    // ---- Quick deploy ----

    /// <summary>Deploy from a template: a new id and name, linked or full, size, and cloud-init (user, keys, address); then it starts.</summary>
    [RelayCommand]
    async Task DeployFromTemplate(PveRow? row)
    {
        if (row is not { IsTemplate: true, Session: { } s, Resource: { Type: "qemu" } r }) return;
        int next;
        PveGuestConfig config;
        string[] storages;
        string keys;
        try
        {
            var client = Client(s);
            var keysTask = LocalKeysAsync();
            next = await client.NextIdAsync(CancellationToken.None);
            config = await client.ConfigAsync(row.Guest, CancellationToken.None);
            storages = [.. (await client.StoragesAsync(r.Node!, CancellationToken.None, "images")).Select(x => x.Storage)];
            keys = await keysTask;
        }
        catch (Exception ex) when (ex is ArgumentException || IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("Deploy", ex.Message);
            return;
        }
        var ci = PveCloudInitSettings.From(config.All);
        var disk = PveCloudInit.BootDisk(config.All) is { } boot ? PveCloudInit.SizeGiB(config.All[boot]) : null;
        const string Same = "(same as the template)", Linked = "Linked clone", Full = "Full clone";
        var intro = ci.Drive is null
            ? $"{row.Name} has no cloud-init drive: user, keys and address apply only once you add one (its details > Cloud-Init)."
            : "Clones the template, sets its size and cloud-init, and starts it. Linked clones share the template's disks: fast and small.";
        var nics = ci.Nics.Count > 0 ? ci.Nics : [0];
        var form = new BrokerFormViewModel($"Deploy from {row.Name}", "Deploy", intro)
        {
            BrokerField.Text("VM id", next.ToString(CultureInfo.InvariantCulture)),
            BrokerField.Text("Name", "", "web-01"),
            BrokerField.Choice("Target node", [.. s.Nodes], r.Node),
            BrokerField.Choice("Mode", [Linked, Full]),
            BrokerField.Choice("Target storage", [Same, .. storages], Same, "Full clones only"),
            BrokerField.Text("Cores", (config.Cores ?? 2).ToString(CultureInfo.InvariantCulture)),
            BrokerField.Text("Memory (MiB)", (config.MemoryMiB ?? 2048).ToString(CultureInfo.InvariantCulture)),
            BrokerField.Text("Disk size (GiB)", disk is { } d ? Math.Ceiling(d).ToString(CultureInfo.InvariantCulture) : "", help: "The boot disk grows to this size; it can't shrink"),
        };
        foreach (var field in CloudInitFields(ci, keys, nics)) form.Add(field);
        form.Add(BrokerField.Check("Start after deploying", true));
        form.Validate = f => Number(f, "VM id", 100) ?? (f.Value("Name").Trim().Length == 0 ? "Give it a name." : null) ?? Number(f, "Cores", 1) ?? Number(f, "Memory (MiB)", 16)
            ?? (f.Value("Disk size (GiB)").Trim().Length > 0 ? Number(f, "Disk size (GiB)", 1) : null) ?? CheckCloudInit(f, nics);
        if (await Ui.ShowDialogAsync(form) != true) return;
        int I(string label) => int.Parse(form.Value(label), CultureInfo.InvariantCulture);
        var name = form.Value("Name").Trim();
        var deploy = new PveDeploy(row.Guest, I("VM id"), name)
        {
            TargetNode = form.Value("Target node") is var tn && tn != r.Node ? tn : null,
            Full = form.Value("Mode") == Full,
            Storage = form.Value("Target storage") is var st && st != Same ? st : null,
            Cores = I("Cores") is var cores && cores != config.Cores ? cores : null,
            MemoryMiB = I("Memory (MiB)") is var mem && mem != config.MemoryMiB ? mem : null,
            DiskGiB = int.TryParse(form.Value("Disk size (GiB)"), CultureInfo.InvariantCulture, out var gib) && (disk is null || gib > disk) ? gib : null,
            CloudInit = CloudInitUpdate(form, ci, nics),
            Start = form.Checked("Start after deploying"),
        };
        form[CiPassword].Value = "";
        var progress = new Progress<string>(text => row.Busy = text);
        if (await RunTaskAsync(s, row, "Deploying…", $"Deploy {name}", (c, ct) => c.DeployAsync(deploy, progress, ct)))
            Ui.Notify("Deployed", $"{name} ({deploy.VmId}) on {deploy.Guest.Node}{(deploy.Start ? ", starting" : "")}.", UiNotice.Success);
    }

    // ---- Template from a cloud image ----

    const string CustomImage = "Custom URL";

    /// <summary>
    /// New template from a cloud image (Debian, Ubuntu, Rocky, Alma, or any qcow2/raw/vmdk URL): Proxmox downloads it to a storage
    /// with the Import content type (Proxmox VE 8.4 or later), imports it as the boot disk, adds cloud-init, a serial console and
    /// the guest agent, and makes it a template to deploy from.
    /// </summary>
    [RelayCommand]
    async Task CreateCloudTemplate(PveRow? row)
    {
        if (row?.Session is not { } s) return;
        var node = row.Node ?? row.Resource?.Node ?? s.Nodes.FirstOrDefault();
        if (node is null)
        {
            _ = Ui.AlertAsync("New template", "Connect first: the node isn't known yet.");
            return;
        }
        int next;
        PveStorage[] storages;
        string[] bridges;
        string keys;
        try
        {
            var client = Client(s);
            var keysTask = LocalKeysAsync();
            next = await client.NextIdAsync(CancellationToken.None);
            storages = await client.StoragesAsync(node, CancellationToken.None);
            bridges = [.. (await client.NetworkAsync(node, CancellationToken.None, "any_bridge")).Select(b => b.Iface).Order(StringComparer.Ordinal)];
            keys = await keysTask;
        }
        catch (Exception ex) when (ex is ArgumentException || IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("New template", ex.Message);
            return;
        }
        var imports = storages.Where(x => x.Holds("import") && x.Active != 0).Select(x => x.Storage).ToArray();
        if (imports.Length == 0)
        {
            _ = Ui.AlertAsync("New template from a cloud image",
                $"No storage of {node} takes disk images to import. In Proxmox VE 8.4 or later, add the Import content type to a file storage (Datacenter > Storage > local > Edit > Content: Import).");
            return;
        }
        var images = storages.Where(x => x.Holds("images") && x.Active != 0).Select(x => x.Storage).ToArray();
        var first = PveCloudInit.Images[0];
        var form = new BrokerFormViewModel($"New template from a cloud image on {node}", "Create template",
            "Proxmox downloads the image itself (once: it stays on the import storage), imports it as the boot disk, and adds a cloud-init drive, a serial console and the guest agent.")
        {
            BrokerField.Choice("Image", [.. PveCloudInit.Images.Select(i => i.Name), CustomImage]),
            BrokerField.Text("URL", first.Url, "https://…/image.qcow2", "qcow2, raw or vmdk; an .img is taken as qcow2", mono: true),
            BrokerField.Text("Template id", next.ToString(CultureInfo.InvariantCulture)),
            BrokerField.Text("Name", Slug(first.Name)),
            BrokerField.Choice("Download to", imports, help: "A storage with the Import content type"),
            BrokerField.Choice("Disk storage", images, help: "Where the template's disk goes"),
            BrokerField.Text("Disk size (GiB)", "16", help: "The image's disk grows to this size"),
            BrokerField.Text("Cores", "2"),
            BrokerField.Text("Memory (MiB)", "2048"),
            BrokerField.Choice("Bridge", [.. bridges, NoBridge]),
        };
        foreach (var field in CloudInitFields(null, keys, [0], first.User)) form.Add(field);
        var picked = first.Name;
        form.Changed = f =>
        {
            if (f.Value("Image") == picked) return;
            picked = f.Value("Image");
            if (PveCloudInit.Images.FirstOrDefault(i => i.Name == picked) is not { } image) return;
            (f["URL"].Value, f["Name"].Value, f[CiUser].Value) = (image.Url, Slug(image.Name), image.User);
        };
        form.Validate = f => Number(f, "Template id", 100) ?? (f.Value("Name").Trim().Length == 0 ? "Give it a name." : null) ?? ImportError(f.Value("URL"))
            ?? (f.Value("Disk storage").Length == 0 ? "Pick a disk storage." : null) ?? Number(f, "Disk size (GiB)", 1) ?? Number(f, "Cores", 1) ?? Number(f, "Memory (MiB)", 16)
            ?? CheckCloudInit(f, [0]);
        if (await Ui.ShowDialogAsync(form) != true) return;
        int I(string label) => int.Parse(form.Value(label), CultureInfo.InvariantCulture);
        var name = form.Value("Name").Trim();
        var t = new PveCloudTemplate(node, I("Template id"), name, form.Value("URL").Trim(), form.Value("Download to"), form.Value("Disk storage"))
        {
            Cores = I("Cores"), MemoryMiB = I("Memory (MiB)"), DiskGiB = I("Disk size (GiB)"),
            Bridge = form.Value("Bridge") is var br && br != NoBridge ? br : null,
            CloudInit = CloudInitUpdate(form, null, [0]),
        };
        form[CiPassword].Value = "";
        var busyRow = row.IsNode ? row : null;
        var progress = new Progress<string>(text => { if (busyRow is not null) busyRow.Busy = text; });
        if (await RunTaskAsync(s, busyRow, "Creating the template…", $"Template {name}", (c, ct) => c.CreateCloudTemplateAsync(t, progress, ct)))
            Ui.Notify("Template ready", $"{name} ({t.VmId}) on {node}: right-click it > Deploy from template.", UiNotice.Success);
    }

    static string? ImportError(string url)
    {
        try
        {
            PveCloudInit.ImportName(url);
            return null;
        }
        catch (ArgumentException ex) { return ex.Message; }
    }

    /// <summary>"Ubuntu 24.04 LTS (noble)" → "ubuntu-24-04-lts-noble-cloud".</summary>
    static string Slug(string name) =>
        string.Join('-', new string([.. name.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries)) + "-cloud";
}
