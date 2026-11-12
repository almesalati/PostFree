using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using PostFree.Core.Ssh;

namespace PostFree.Core.Proxmox;

/// <summary>An API call failed: the HTTP status and Proxmox's own reason (with the parameter errors, when it gave any).</summary>
public class PveApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// The server's certificate isn't signed by a trusted root and isn't the pinned one. <see cref="Fingerprint"/> is what to pin
/// (<see cref="PveConnection.Fingerprint"/>) once the user trusts it; <see cref="Changed"/>: another certificate was pinned.
/// </summary>
public sealed class PveCertificateException(string fingerprint, string subject, bool changed) : Exception(changed
    ? $"The server's certificate changed (now {fingerprint}). Trust it only if you replaced it."
    : $"The server's certificate ({subject}) isn't trusted. Its SHA-256 fingerprint is {fingerprint}.")
{
    public string Fingerprint { get; } = fingerprint;
    public string Subject { get; } = subject;
    public bool Changed { get; } = changed;
}

/// <summary>A password login needs a second factor: the user and the kinds the account has ("totp", "recovery", "webauthn", "yubico").</summary>
public sealed record PveSecondFactor(string User, IReadOnlyList<string> Kinds);

public enum PveGuestKind { Qemu, Lxc }

/// <summary>A guest by where it lives: its node, kind and id. <see cref="Path"/> is its API path.</summary>
public readonly record struct PveGuest(string Node, PveGuestKind Kind, int VmId)
{
    public string Path => $"nodes/{Uri.EscapeDataString(Node)}/{(Kind == PveGuestKind.Qemu ? "qemu" : "lxc")}/{VmId}";
}

/// <summary>A row of <c>/cluster/resources</c>: a node, guest (qemu, lxc), storage, pool or SDN zone, with its live usage.</summary>
public sealed record PveResource
{
    /// <summary>"qemu/100", "node/pve", "storage/pve/local".</summary>
    public string Id { get; init; } = "";
    /// <summary>"node", "qemu", "lxc", "storage", "pool", "sdn".</summary>
    public string Type { get; init; } = "";
    public string? Node { get; init; }
    public int? VmId { get; init; }
    public string? Name { get; init; }
    /// <summary>"running", "stopped", "paused" (guests); "online", "offline" (nodes); "available" (storage).</summary>
    public string? Status { get; init; }
    /// <summary>CPU use, 0-1 of <see cref="MaxCpu"/>.</summary>
    public double? Cpu { get; init; }
    public double? MaxCpu { get; init; }
    public long? Mem { get; init; }
    public long? MaxMem { get; init; }
    public long? Disk { get; init; }
    public long? MaxDisk { get; init; }
    /// <summary>Seconds.</summary>
    public long? Uptime { get; init; }
    public int? Template { get; init; }
    /// <summary>";"-separated.</summary>
    public string? Tags { get; init; }
    public string? Pool { get; init; }
    public string? Storage { get; init; }
    public string? Lock { get; init; }
    public string? HaState { get; init; }
    public long? NetIn { get; init; }
    public long? NetOut { get; init; }

    [JsonIgnore] public bool IsTemplate => Template == 1;
    [JsonIgnore] public bool IsGuest => Type is "qemu" or "lxc";
    /// <summary>The guest this row is; only for qemu and lxc rows.</summary>
    [JsonIgnore] public PveGuest Guest => new(Node ?? "", Type == "lxc" ? PveGuestKind.Lxc : PveGuestKind.Qemu, VmId ?? 0);
    [JsonIgnore] public IReadOnlyList<string> TagList => string.IsNullOrEmpty(Tags) ? [] : Tags.Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries);
}

public sealed record PveVersion
{
    public string Version { get; init; } = "";

    /// <summary>"8.2.4" as a number to compare (<see cref="PveFeatures"/>); null when it can't be read.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public System.Version? Number => System.Version.TryParse(new string([.. Version.TakeWhile(c => char.IsDigit(c) || c == '.')]).TrimEnd('.'), out var v) ? v : null;
    public string? Release { get; init; }
    public string? RepoId { get; init; }
}

/// <summary>A row of <c>/cluster/status</c>: the cluster itself ("cluster") or a node ("node").</summary>
public sealed record PveClusterStatus
{
    public string Type { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Id { get; init; }
    public string? Ip { get; init; }
    public int? Online { get; init; }
    public int? Local { get; init; }
    public int? NodeId { get; init; }
    public int? Quorate { get; init; }
    public int? Nodes { get; init; }
}

/// <summary>A task's state (<c>/nodes/{n}/tasks/{upid}/status</c>). Done when stopped; it worked when the exit status is "OK".</summary>
public sealed record PveTaskStatus
{
    public string Upid { get; init; } = "";
    public string? Node { get; init; }
    /// <summary>"running" or "stopped".</summary>
    public string Status { get; init; } = "";
    /// <summary>"OK", "WARNINGS: n", or the error.</summary>
    public string? ExitStatus { get; init; }
    public string? Type { get; init; }
    public string? Id { get; init; }
    public string? User { get; init; }
    public long? StartTime { get; init; }

    [JsonIgnore] public bool Running => Status == "running";
    [JsonIgnore] public bool Succeeded => !Running && (ExitStatus == "OK" || ExitStatus?.StartsWith("WARNINGS", StringComparison.Ordinal) == true);
}

/// <summary>A line of a task's log: its number (1-based) and text.</summary>
public sealed record PveLogLine
{
    [JsonPropertyName("n")] public int Number { get; init; }
    [JsonPropertyName("t")] public string Text { get; init; } = "";
}

/// <summary>A row of <c>/cluster/tasks</c>: recent and running tasks of every node.</summary>
public sealed record PveTask
{
    public string Upid { get; init; } = "";
    public string? Node { get; init; }
    public string? Type { get; init; }
    public string? Id { get; init; }
    public string? User { get; init; }
    public long? StartTime { get; init; }
    public long? EndTime { get; init; }
    /// <summary>The exit status once it ended ("OK" or the error); null while it runs.</summary>
    public string? Status { get; init; }
}

public sealed record PveSnapshot
{
    /// <summary>"current" is the running state, not a snapshot (its <see cref="Parent"/> is the latest one).</summary>
    public string Name { get; init; } = "";
    public string? Description { get; init; }
    public long? SnapTime { get; init; }
    public int? VmState { get; init; }
    public string? Parent { get; init; }

    [JsonIgnore] public bool IsCurrent => Name == "current";
    [JsonIgnore] public bool WithRam => VmState == 1;
}

/// <summary>A volume on a storage: a backup, an ISO image, a container template or a disk.</summary>
public sealed record PveVolume
{
    /// <summary>"local:backup/vzdump-qemu-100-2025_01_01-00_00_00.vma.zst".</summary>
    public string VolId { get; init; } = "";
    /// <summary>"backup", "iso", "vztmpl", "images", "rootdir".</summary>
    public string? Content { get; init; }
    public string? Format { get; init; }
    public long? Size { get; init; }
    public long? CTime { get; init; }
    public int? VmId { get; init; }
    public string? Notes { get; init; }
    public int? Protected { get; init; }
    /// <summary>A backup's guest kind: "qemu" or "lxc".</summary>
    public string? Subtype { get; init; }

    /// <summary>The volume's name without its storage ("vzdump-qemu-100-….vma.zst").</summary>
    [JsonIgnore] public string FileName => VolId[(VolId.LastIndexOf('/') is var s and >= 0 ? s + 1 : VolId.IndexOf(':') + 1)..];
}

/// <summary>A storage of a node (<c>/nodes/{n}/storage</c>), with its space.</summary>
public sealed record PveStorage
{
    public string Storage { get; init; } = "";
    public string? Type { get; init; }
    /// <summary>","-separated: "images,rootdir,iso,vztmpl,backup,snippets".</summary>
    public string? Content { get; init; }
    public int? Active { get; init; }
    public int? Enabled { get; init; }
    public int? Shared { get; init; }
    public long? Avail { get; init; }
    public long? Total { get; init; }
    public long? Used { get; init; }

    public bool Holds(string content) => Content?.Split(',').Contains(content) == true;
}

/// <summary>A network interface of a node (<c>/nodes/{n}/network</c>): a bridge, bond, VLAN or NIC.</summary>
public sealed record PveNetwork
{
    public string Iface { get; init; } = "";
    /// <summary>"bridge", "OVSBridge", "bond", "eth", "vlan"…</summary>
    public string? Type { get; init; }
    public int? Active { get; init; }
    public int? Autostart { get; init; }
    public string? Address { get; init; }
    public string? Cidr { get; init; }
    public string? Gateway { get; init; }
    public string? Comments { get; init; }
    [JsonPropertyName("bridge_ports")] public string? BridgePorts { get; init; }
}

/// <summary>A sample of <c>rrddata</c> (a node's or a guest's). Nodes report memory as memused/memtotal, guests as mem/maxmem.</summary>
public sealed record PveRrdPoint
{
    public long Time { get; init; }
    public double? Cpu { get; init; }
    public double? MaxCpu { get; init; }
    public double? Mem { get; init; }
    public double? MaxMem { get; init; }
    public double? MemUsed { get; init; }
    public double? MemTotal { get; init; }
    public double? Disk { get; init; }
    public double? MaxDisk { get; init; }
    public double? NetIn { get; init; }
    public double? NetOut { get; init; }
    public double? DiskRead { get; init; }
    public double? DiskWrite { get; init; }
    public double? LoadAvg { get; init; }
    public double? IoWait { get; init; }
    public double? RootUsed { get; init; }
    public double? RootTotal { get; init; }

    [JsonIgnore] public double? Memory => Mem ?? MemUsed;
    [JsonIgnore] public double? MemoryTotal => MaxMem ?? MemTotal;
}

/// <summary><c>GET …/qemu/{id}/migrate</c>: can it move now, and where to.</summary>
public sealed record PveMigrateCheck
{
    public int? Running { get; init; }
    [JsonPropertyName("allowed_nodes")] public string[]? AllowedNodes { get; init; }
    [JsonPropertyName("not_allowed_nodes")] public Dictionary<string, System.Text.Json.JsonElement>? NotAllowedNodes { get; init; }
    [JsonPropertyName("local_disks")] public System.Text.Json.JsonElement[]? LocalDisks { get; init; }
    [JsonPropertyName("local_resources")] public string[]? LocalResources { get; init; }
}

/// <summary>A guest's configuration: the common fields typed, every key as text in <see cref="All"/> (disks, NICs…).</summary>
public sealed record PveGuestConfig(
    PveGuestKind Kind, string? Name, int? Cores, int? Sockets, int? MemoryMiB, string? Description, string? Tags, bool OnBoot, string? OsType,
    string? Digest, IReadOnlyDictionary<string, string> All)
{
    public HostOs? Os => PveClient.OsOf(OsType);
}

/// <summary>What <see cref="PveClient.UpdateConfigAsync"/> changes: null leaves a field as it is; <see cref="Delete"/> removes keys.</summary>
public sealed record PveConfigUpdate
{
    public string? Name { get; init; }
    public int? Cores { get; init; }
    public int? MemoryMiB { get; init; }
    public string? Description { get; init; }
    /// <summary>";"-separated, as Proxmox keeps them.</summary>
    public string? Tags { get; init; }
    public bool? OnBoot { get; init; }
    /// <summary>Any other keys, as Proxmox spells them ("net0", "cpu", "balloon").</summary>
    public IReadOnlyDictionary<string, string>? Other { get; init; }
    public IReadOnlyList<string>? Delete { get; init; }
    /// <summary>The config's digest as read: the update fails if someone changed it since.</summary>
    public string? Digest { get; init; }
}

/// <summary>A new VM (<see cref="PveClient.CreateVmAsync"/>). Without a <see cref="Storage"/> it has no disk.</summary>
public sealed record PveNewVm(string Node, int VmId, string Name)
{
    public int Cores { get; init; } = 2;
    public int MemoryMiB { get; init; } = 2048;
    /// <summary>"l26", "win11", "other".</summary>
    public string OsType { get; init; } = "l26";
    public string? Storage { get; init; }
    public int DiskGiB { get; init; } = 32;
    /// <summary>An ISO volume ("local:iso/debian.iso") in the CD drive.</summary>
    public string? Iso { get; init; }
    /// <summary>The bridge of its NIC ("vmbr0"); null: no NIC.</summary>
    public string? Bridge { get; init; } = "vmbr0";
    public bool Start { get; init; }
}

/// <summary>A new container (<see cref="PveClient.CreateLxcAsync"/>).</summary>
public sealed record PveNewLxc(string Node, int VmId, string Hostname, string Template, string Storage)
{
    public int Cores { get; init; } = 1;
    public int MemoryMiB { get; init; } = 512;
    public int DiskGiB { get; init; } = 8;
    public string? Bridge { get; init; } = "vmbr0";
    /// <summary>A static address with its prefix ("192.168.1.50/24"); null: DHCP.</summary>
    public string? Ip { get; init; }
    /// <summary>The gateway of a static <see cref="Ip"/>.</summary>
    public string? Gateway { get; init; }
    /// <summary>root's password; local only, sent to Proxmox and never saved.</summary>
    public string? Password { get; init; }
    public string? SshPublicKeys { get; init; }
    public bool Unprivileged { get; init; } = true;
    public bool Start { get; init; }
}

/// <summary>A guest's network interface and its addresses (guest agent for qemu, the container's view for lxc).</summary>
public sealed record PveNic(string Name, string? Mac, IReadOnlyList<IPAddress> Addresses);

/// <summary>
/// A guest's or node's graphical console over the API's websocket (<c>vncproxy</c> then <c>vncwebsocket</c>): connect to
/// <see cref="WebSocketUri"/> with <see cref="Headers"/> (the API's authentication), validate TLS with
/// <see cref="ValidateCertificate"/> (null: the system's validation), then speak RFB with <see cref="Password"/>.
/// </summary>
public sealed record VncEndpoint(Uri WebSocketUri, string Password, IReadOnlyList<KeyValuePair<string, string>> Headers, Func<X509Certificate2?, bool>? ValidateCertificate);

/// <summary>Where a terminal over termproxy opens: a node's shell, a container's console, or a VM's serial port.</summary>
public readonly record struct PveTermTarget(string Node, PveGuestKind? Kind = null, int VmId = 0, string Serial = "serial0")
{
    /// <summary>A node's shell running Proxmox's own command instead ("upgrade": the package upgrade).</summary>
    public string? Command { get; init; }

    public static PveTermTarget NodeShell(string node) => new(node);
    public static PveTermTarget NodeUpgrade(string node) => new(node) { Command = "upgrade" };
    public static PveTermTarget Console(PveGuest guest) => new(guest.Node, guest.Kind, guest.VmId);

    public string Path => Kind is { } k ? new PveGuest(Node, k, VmId).Path : $"nodes/{Uri.EscapeDataString(Node)}";
}

/// <summary>Commands to run on a node over SSH (the existing SSH connections) for a guest's console without the API.</summary>
public static class PveSsh
{
    /// <summary><c>pct enter 101</c>: a root shell in a container.</summary>
    public static string EnterContainer(int vmId) => $"pct enter {vmId}";

    /// <summary><c>qm terminal 100</c>: a VM's serial console (serial0; leave with Ctrl+O).</summary>
    public static string VmTerminal(int vmId, string serial = "serial0") => serial == "serial0" ? $"qm terminal {vmId}" : $"qm terminal {vmId} -iface {serial}";
}

/// <summary>The API's <c>{"data": …}</c> envelope.</summary>
internal sealed class PveData<T>
{
    public T? Data { get; set; }
}

internal sealed class PveTicket
{
    public string? Username { get; set; }
    public string? Ticket { get; set; }
    public string? CSRFPreventionToken { get; set; }
    public int? NeedTFA { get; set; }
}

internal sealed class PveProxyTicket
{
    public int Port { get; set; }
    public string Ticket { get; set; } = "";
    public string? User { get; set; }
    public string? Password { get; set; }
    public string? Upid { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(PveData<PveVersion>))]
[JsonSerializable(typeof(PveData<PveResource[]>))]
[JsonSerializable(typeof(PveData<PveClusterStatus[]>))]
[JsonSerializable(typeof(PveData<PveTaskStatus>))]
[JsonSerializable(typeof(PveData<PveLogLine[]>))]
[JsonSerializable(typeof(PveData<PveTask[]>))]
[JsonSerializable(typeof(PveData<PveSnapshot[]>))]
[JsonSerializable(typeof(PveData<PveVolume[]>))]
[JsonSerializable(typeof(PveData<PveStorage[]>))]
[JsonSerializable(typeof(PveData<PveNetwork[]>))]
[JsonSerializable(typeof(PveData<PveRrdPoint[]>))]
[JsonSerializable(typeof(PveData<PveMigrateCheck>))]
[JsonSerializable(typeof(PveData<PveAplTemplate[]>))]
[JsonSerializable(typeof(PveData<PveTicket>))]
[JsonSerializable(typeof(PveData<PveProxyTicket>))]
[JsonSerializable(typeof(PveData<System.Text.Json.JsonElement>))]
internal sealed partial class PveJsonContext : JsonSerializerContext;
