using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>A choice of a combo box: a value and its label (null value: none / the top level).</summary>
public sealed record HostChoice<T>(T? Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A jump host in the dialog's list.</summary>
public sealed record JumpChoice(HostModel Host, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A saved tunnel as the dialog edits it (ports as text until saved).</summary>
public sealed partial class TunnelRow : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTarget))]
    public partial TunnelKind Kind { get; set; } = TunnelKind.Local;
    [ObservableProperty] public partial string BindAddress { get; set; } = "";
    [ObservableProperty] public partial string BindPort { get; set; } = "";
    [ObservableProperty] public partial string TargetHost { get; set; } = "";
    [ObservableProperty] public partial string TargetPort { get; set; } = "";
    public bool HasTarget => Kind != TunnelKind.Dynamic;
    public static IReadOnlyList<TunnelKind> Kinds { get; } = Enum.GetValues<TunnelKind>();
}

/// <summary>
/// New / Edit / Duplicate host (modal): address, SSH login (password, key file with passphrase, keyboard-interactive, default keys),
/// jump hosts, folder, labels, environment, OS, description, inventory link, remote desktop and saved tunnels. Secrets go to local state.
/// Test connection connects once (not pooled) off the UI thread.
/// </summary>
public sealed partial class HostDialogViewModel : ObservableObject
{
    readonly HostsViewModel _owner;
    readonly HostModel? _existing;
    readonly bool _duplicate;
    readonly string _originalPassword = "", _originalPassphrase = "";
    readonly Guid _id;

    public HostDialogViewModel(HostsViewModel owner, HostModel? existing, HostGroup? group, bool duplicate = false)
    {
        _owner = owner;
        (_existing, _duplicate) = (existing, duplicate);
        _id = existing is null || duplicate ? Guid.NewGuid() : existing.Id;
        Title = existing is null ? "New host" : duplicate ? $"Duplicate {existing.Name}" : $"Edit {existing.Name}";
        GroupChoices = [new(null, "(top level)"), .. owner.Tree.AllGroups().Select(g => new HostChoice<HostGroup>(g, PathOf(g)))];
        SelectedGroup = GroupChoices.FirstOrDefault(c => c.Value?.Id == group?.Id) ?? GroupChoices[0];
        JumpChoices = [.. owner.Hosts.Where(h => h.Id != _id).Select(h => new JumpChoice(h, $"{h.Name} ({h.Summary})"))];
        OsChoices = [new(null, "(not set)"), .. Enum.GetValues<HostOs>().Select(o => new HostChoice<HostOs?>(o, o == HostOs.MacOs ? "macOS" : o.ToString()))];
        InfraChoices = [new(null, "(none)"), .. owner.Owner.Infra.Inventory.Items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(i => new HostChoice<Guid?>(i.Id, $"{i.Name} · {i.KindName}"))];
        EnvironmentSuggestions = [.. new[] { "prod", "staging", "dev" }.Concat(owner.Hosts.Select(h => h.Environment).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase)];
        SelectedOs = OsChoices[0];
        SelectedInfra = InfraChoices[0];
        if (existing is null) return;
        Name = duplicate ? UniqueName(existing.Name + " copy") : existing.Name;
        Address = existing.Address;
        Port = existing.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
        User = existing.User ?? "";
        Auth = existing.Auth;
        KeyPath = existing.KeyPath ?? "";
        foreach (var id in existing.JumpHosts)
            if (JumpChoices.FirstOrDefault(c => c.Host.Id == id) is { } c) Jumps.Add(c);
        Labels = string.Join(", ", existing.Labels);
        Environment = existing.Environment ?? "";
        Description = existing.Description ?? "";
        SelectedOs = OsChoices.FirstOrDefault(c => c.Value == existing.Os) ?? OsChoices[0];
        SelectedInfra = InfraChoices.FirstOrDefault(c => c.Value == existing.InfraItemId) ?? InfraChoices[0];
        Ssh = existing.Protocols.Ssh;
        if (existing.Protocols.Rdp is { } rdp)
            (Rdp, RdpPort, RdpUser, RdpDomain) = (true, rdp.Port?.ToString(CultureInfo.InvariantCulture) ?? "", rdp.User ?? "", rdp.Domain ?? "");
        foreach (var t in existing.Tunnels)
            Tunnels.Add(new TunnelRow
            {
                Id = duplicate ? Guid.NewGuid() : t.Id, Name = t.Name ?? "", Kind = t.Kind, BindAddress = t.BindAddress ?? "",
                BindPort = t.BindPort.ToString(CultureInfo.InvariantCulture), TargetHost = t.TargetHost ?? "",
                TargetPort = t.TargetPort?.ToString(CultureInfo.InvariantCulture) ?? "",
            });
        Password = _originalPassword = owner.Password(existing) ?? "";
        Passphrase = _originalPassphrase = owner.Passphrase(existing) ?? "";
        if (duplicate) (_originalPassword, _originalPassphrase) = ("", ""); // the copy gets its own copy of the secrets
    }

    string UniqueName(string name)
    {
        var candidate = name;
        for (var i = 2; _owner.Hosts.Any(h => string.Equals(h.Name, candidate, StringComparison.OrdinalIgnoreCase)); i++) candidate = $"{name} {i}";
        return candidate;
    }

    static string PathOf(HostGroup g) => g.Parent is { Name.Length: > 0 } p ? PathOf(p) + " / " + g.Name : g.Name;

    public string Title { get; }
    public IReadOnlyList<SshAuthKind> AuthKinds { get; } = Enum.GetValues<SshAuthKind>();
    public IReadOnlyList<HostChoice<HostGroup>> GroupChoices { get; }
    public IReadOnlyList<JumpChoice> JumpChoices { get; }
    public IReadOnlyList<HostChoice<HostOs?>> OsChoices { get; }
    public IReadOnlyList<HostChoice<Guid?>> InfraChoices { get; }
    public IReadOnlyList<string> EnvironmentSuggestions { get; }
    public HostGroup? Group => SelectedGroup?.Value;

    [ObservableProperty] public partial HostChoice<HostGroup>? SelectedGroup { get; set; }
    [ObservableProperty] public partial HostChoice<HostOs?>? SelectedOs { get; set; }
    [ObservableProperty] public partial HostChoice<Guid?>? SelectedInfra { get; set; }
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty] public partial string Port { get; set; } = "";
    [ObservableProperty] public partial string User { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesPassword), nameof(UsesKey), nameof(IsPrivateKey))]
    public partial SshAuthKind Auth { get; set; } = SshAuthKind.Password;
    [ObservableProperty] public partial string KeyPath { get; set; } = "";
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial string Passphrase { get; set; } = "";
    [ObservableProperty] public partial string Labels { get; set; } = "";
    [ObservableProperty] public partial string Environment { get; set; } = "";
    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial bool Ssh { get; set; } = true;
    [ObservableProperty] public partial bool Rdp { get; set; }
    [ObservableProperty] public partial string RdpPort { get; set; } = "";
    [ObservableProperty] public partial string RdpUser { get; set; } = "";
    [ObservableProperty] public partial string RdpDomain { get; set; } = "";
    [ObservableProperty] public partial JumpChoice? JumpToAdd { get; set; }

    public ObservableCollection<JumpChoice> Jumps { get; } = [];
    public ObservableCollection<TunnelRow> Tunnels { get; } = [];

    [ObservableProperty] public partial bool IsTesting { get; private set; }
    [ObservableProperty] public partial string TestResult { get; private set; } = "";
    [ObservableProperty] public partial bool TestFailed { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    public bool UsesPassword => Auth is SshAuthKind.Password or SshAuthKind.KeyboardInteractive;
    public bool UsesKey => Auth is SshAuthKind.PrivateKey or SshAuthKind.DefaultKeys;
    public bool IsPrivateKey => Auth == SshAuthKind.PrivateKey;

    [RelayCommand]
    void AddJump()
    {
        if (JumpToAdd is { } c && !Jumps.Contains(c)) Jumps.Add(c);
        JumpToAdd = null;
    }

    [RelayCommand] void RemoveJump(JumpChoice? c) { if (c is not null) Jumps.Remove(c); }

    [RelayCommand] void AddTunnel() => Tunnels.Add(new TunnelRow { BindPort = "", TargetHost = "127.0.0.1" });

    [RelayCommand] void RemoveTunnel(TunnelRow? row) { if (row is not null) Tunnels.Remove(row); }

    [RelayCommand]
    async Task BrowseKey()
    {
        if (await Ui.PickOpenFileAsync("Private key", "All files|*.*") is { } path) KeyPath = path;
    }

    static int? PortOf(string text) => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536 ? p : null;

    /// <summary>The host as edited (a copy: the live one changes only when the file is re-read).</summary>
    HostModel Model()
    {
        var m = _existing is null ? new HostModel() : HostsViewModel.Clone(_existing);
        if (_duplicate) (m.Path, m.Seq) = ("", 0);
        m.Id = _id;
        static string? Blank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        m.Name = Name.Trim();
        m.Address = Address.Trim();
        m.Port = PortOf(Port) is var p and not 22 ? p : null;
        m.User = Blank(User);
        m.Auth = Auth;
        m.KeyPath = Auth == SshAuthKind.PrivateKey ? Blank(KeyPath) : null;
        m.JumpHosts = [.. Jumps.Select(j => j.Host.Id)];
        m.Labels = [.. Labels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];
        m.Environment = Blank(Environment);
        m.Description = Blank(Description);
        m.Os = SelectedOs?.Value;
        m.InfraItemId = SelectedInfra?.Value;
        m.Protocols = new HostProtocols { Ssh = Ssh, Rdp = Rdp ? new RdpSettings { Port = PortOf(RdpPort) is var rp and not 3389 ? rp : null, User = Blank(RdpUser), Domain = Blank(RdpDomain) } : null };
        m.Tunnels = [.. Tunnels.Select(t => new HostTunnel
        {
            Id = t.Id, Name = Blank(t.Name), Kind = t.Kind, BindAddress = Blank(t.BindAddress) is { } b && b != "127.0.0.1" ? b : null,
            BindPort = PortOf(t.BindPort) ?? 0, TargetHost = t.HasTarget ? Blank(t.TargetHost) : null, TargetPort = t.HasTarget ? PortOf(t.TargetPort) : null,
        })];
        return m;
    }

    public (HostModel Host, string? Password, bool PasswordChanged, string? Passphrase, bool PassphraseChanged) Result() =>
        (Model(), Password, Password != _originalPassword, Passphrase, Passphrase != _originalPassphrase);

    /// <summary>Checks the fields; the window closes with Save only when this is true.</summary>
    public bool Validate()
    {
        Error = Name.Trim().Length == 0 ? "Give the host a name."
            : Address.Trim().Length == 0 ? "Enter the host name or IP address."
            : Port.Trim().Length > 0 && PortOf(Port) is null ? "The port must be a number from 1 to 65535."
            : Rdp && RdpPort.Trim().Length > 0 && PortOf(RdpPort) is null ? "The remote desktop port must be a number from 1 to 65535."
            : Auth == SshAuthKind.PrivateKey && KeyPath.Trim().Length == 0 ? "Pick the private key file."
            : Tunnels.FirstOrDefault(t => PortOf(t.BindPort) is null || t.HasTarget && PortOf(t.TargetPort) is null) is { } bad
                ? $"Tunnel {(bad.Name.Length > 0 ? bad.Name : Tunnels.IndexOf(bad) + 1)}: give it a listening port and a target port (1-65535)."
            : _owner.Hosts.Any(h => h.Id != _id && string.Equals(h.Name, Name.Trim(), StringComparison.OrdinalIgnoreCase))
                ? "Another host has this name." : null;
        return Error is null;
    }

    [RelayCommand]
    async Task Test()
    {
        if (IsTesting) return;
        if (Address.Trim().Length == 0)
        {
            (TestFailed, TestResult) = (true, "Enter an address first.");
            return;
        }
        (IsTesting, TestFailed, TestResult) = (true, false, "Connecting…");
        var model = Model();
        try
        {
            var target = SshTarget.From(model, id => id == model.Id ? model : _owner.Tree.Find(id),
                h => h.Id == model.Id ? (Password, Passphrase) : (_owner.Password(h), _owner.Passphrase(h)), _owner.Owner.Databases.Variables().Resolve, _owner.Root);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var version = await _owner.Connections.TestAsync(target, cts.Token);
            TestResult = $"Connected · {target.Route} · {version}";
        }
        catch (Exception ex) when (SshConnections.IsConnectError(ex))
        {
            TestFailed = true;
            TestResult = SshConnections.Describe(ex);
        }
        finally { IsTesting = false; }
    }
}
