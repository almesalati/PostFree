using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>Organizing hosts: order and move them (drag and drop, Move to, sort), and edit many at once (labels, environment, sign-in).</summary>
public sealed partial class HostsViewModel
{
    /// <summary>The usual environments, then the ones in use (the dialog's suggestions, the menu's entries).</summary>
    public IReadOnlyList<string> EnvironmentNames =>
        [.. new[] { "prod", "staging", "dev" }.Concat(Hosts.Select(h => h.Environment).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Puts hosts and folders into <paramref name="target"/> (null: the top level), in front of the row <paramref name="before"/> or
    /// after the others. A folder never goes into itself or one of its own folders; what is inside a moved folder goes along.
    /// </summary>
    Task PlaceAsync(IReadOnlyList<HostNode> nodes, HostGroup? target, Guid? before)
    {
        var (hosts, groups) = Outermost(nodes);
        groups.RemoveAll(g => IsInside(target, g));
        var parent = target ?? Tree.Root;
        if (before is null)
        {
            hosts.RemoveAll(h => Real(h.Group)?.Id == target?.Id);
            groups.RemoveAll(g => Real(g.Parent)?.Id == target?.Id);
        }
        if (hosts.Count + groups.Count == 0) return Task.CompletedTask;
        var moved = hosts.Select(h => h.Id).Concat(groups.Select(g => g.Id)).ToHashSet();
        var hostOrder = Arrange(parent.Hosts, hosts, h => h.Id, before);
        var groupOrder = Arrange(parent.Groups, groups, g => g.Id, before);
        var dir = DirOf(target);
        return Track(Locked(() => Task.Run(() => Owner.Store.WriteBatched(() =>
        {
            Renumber(groupOrder, g => g.Id, g => g.Seq, moved, (g, seq) => SaveAt(g, seq, dir));
            Renumber(hostOrder, h => h.Id, h => h.Seq, moved, (h, seq) => SaveAt(h, seq, dir));
        })), $"Move {hosts.Count + groups.Count} host item{(hosts.Count + groups.Count == 1 ? "" : "s")}"));
    }

    void SaveAt(HostModel host, int seq, string dir)
    {
        var copy = Clone(host);
        copy.Seq = seq;
        Owner.Store.Save(copy, dir);
    }

    void SaveAt(HostGroup group, int seq, string dir)
    {
        var copy = group.Copy();
        copy.Seq = seq;
        Owner.Store.Save(copy, dir);
    }

    static bool IsInside(HostGroup? group, HostGroup ancestor)
    {
        for (; group is not null; group = group.Parent)
            if (group.Id == ancestor.Id) return true;
        return false;
    }

    /// <summary>The siblings in their new order: <paramref name="moved"/> in front of <paramref name="before"/>, or last.</summary>
    static List<T> Arrange<T>(List<T> siblings, List<T> moved, Func<T, Guid> id, Guid? before)
    {
        var ids = moved.Select(id).ToHashSet();
        var order = siblings.Where(s => !ids.Contains(id(s))).ToList();
        var at = before is { } b ? order.FindIndex(s => id(s) == b) : -1;
        order.InsertRange(at < 0 ? order.Count : at, moved);
        return order;
    }

    /// <summary>Saves the items whose position changed, keeping every other Seq: each rewritten file shows up in the workspace's git history.</summary>
    static void Renumber<T>(List<T> order, Func<T, Guid> id, Func<T, int> seqOf, HashSet<Guid> moved, Action<T, int> save)
    {
        var previous = -1;
        foreach (var item in order)
        {
            var isMoved = moved.Contains(id(item));
            var seq = isMoved || seqOf(item) <= previous ? previous + 1 : seqOf(item);
            if (isMoved || seq != seqOf(item)) save(item, seq);
            previous = seq;
        }
    }

    /// <summary>Sorts a folder's hosts and subfolders by name (null: the top level).</summary>
    public Task SortAsync(HostGroup? group)
    {
        var parent = group ?? Tree.Root;
        var dir = DirOf(group);
        List<HostGroup> groups = [.. parent.Groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)];
        List<HostModel> hosts = [.. parent.Hosts.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)];
        return Track(Locked(() => Task.Run(() => Owner.Store.WriteBatched(() =>
        {
            Renumber(groups, g => g.Id, g => g.Seq, [], (g, seq) => SaveAt(g, seq, dir));
            Renumber(hosts, h => h.Id, h => h.Seq, [], (h, seq) => SaveAt(h, seq, dir));
        })), $"Sort {(group is null ? "hosts" : group.Name)}"));
    }

    [RelayCommand] Task SortFolder(HostNode? node) => SortAsync(node?.Group);

    /// <summary>Moves the selected hosts and folders into <paramref name="target"/> (null: the top level).</summary>
    [RelayCommand]
    Task MoveTo(HostGroup? target) => PlaceAsync(Selection, Real(target), null);

    /// <summary>Asks for a name, adds the folder (next to the selection's first item) and moves the selection into it.</summary>
    [RelayCommand]
    async Task MoveToNewFolder()
    {
        var nodes = Selection;
        var first = nodes.FirstOrDefault();
        if (await NewGroupAsync(Real(first?.Group?.Parent ?? first?.Host?.Group)) is not { } id) return;
        if (Tree.AllGroups().FirstOrDefault(x => x.Id == id) is { } folder) await PlaceAsync(nodes, folder, null);
    }

    /// <summary>
    /// A drag ends on <paramref name="target"/>: <paramref name="before"/> places in front of that row, else into that folder; empty
    /// space is the top level, and the Favourites section adds the hosts to favourites.
    /// </summary>
    public Task DropOnto(IReadOnlyList<HostNode> dragged, HostNode? target, bool before)
    {
        if (target is not null && dragged.Contains(target)) return Task.CompletedTask;
        switch (target?.Section)
        {
            case "recent": return Task.CompletedTask;
            case "favorites":
                foreach (var h in Outermost(dragged).Hosts) SetFavorite(h, true);
                return Task.CompletedTask;
        }
        if (target is null) return PlaceAsync(dragged, null, null);
        if (!before) return PlaceAsync(dragged, target.Group, null);
        return PlaceAsync(dragged, Real(target.Group?.Parent ?? target.Host?.Group), target.Group?.Id ?? target.Host!.Id);
    }

    // ---- Many at once (the selection) ----

    [RelayCommand]
    async Task AddLabel()
    {
        var hosts = SelectedHosts();
        if (hosts.Count == 0) return;
        if (await Ui.InputAsync("Add labels", $"Labels for {Count(hosts)} (comma-separated).", "web, nginx") is not { Length: > 0 } text) return;
        var labels = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await UpdateHostsAsync(hosts, h => h.Labels = [.. h.Labels.Union(labels, StringComparer.OrdinalIgnoreCase)], $"Label {Count(hosts)}");
    }

    [RelayCommand]
    Task RemoveLabel(string? label)
    {
        var hosts = SelectedHosts().Where(h => h.Labels.Contains(label ?? "", StringComparer.OrdinalIgnoreCase)).ToList();
        return label is null ? Task.CompletedTask
            : UpdateHostsAsync(hosts, h => h.Labels.RemoveAll(l => string.Equals(l, label, StringComparison.OrdinalIgnoreCase)), $"Unlabel {Count(hosts)}");
    }

    /// <summary>Sets the environment of the selection; empty clears it, null asks for a name.</summary>
    [RelayCommand]
    async Task SetEnvironment(string? env)
    {
        var hosts = SelectedHosts();
        if (hosts.Count == 0) return;
        env ??= await Ui.InputAsync("Environment", $"Environment for {Count(hosts)}.", "prod, staging, dev");
        if (env is null) return;
        var value = string.IsNullOrWhiteSpace(env) ? null : env.Trim();
        await UpdateHostsAsync(hosts, h => h.Environment = value, $"Environment of {Count(hosts)}");
    }

    const string NoChange = "(no change)", NoJump = "(none: connect directly)";

    /// <summary>The login and route of the selected SSH hosts in one form: what is left as it is doesn't change. Secrets go to local state.</summary>
    [RelayCommand]
    async Task EditSignIn()
    {
        var hosts = SelectedHosts().Where(h => h.Protocols.Ssh).ToList();
        if (hosts.Count == 0) return;
        var ids = hosts.Select(h => h.Id).ToHashSet();
        var jumps = Hosts.Where(h => !ids.Contains(h.Id) && h.Protocols.Ssh).ToList();
        var form = new BrokerFormViewModel($"Sign-in of {Count(hosts)}", "Apply", "Only what you fill in changes.");
        form.Add(BrokerField.Text("User", "", "(no change)", mono: true));
        form.Add(BrokerField.Choice("Sign in with", [NoChange, .. HostDialogViewModel.AuthChoices.Select(c => c.Label)]));
        form.Add(BrokerField.Text("Private key file", "", "~/.ssh/id_ed25519", "For sign-in with a private key file.", mono: true));
        form.Add(BrokerField.Password("Password", "", "Kept on this computer only. Empty: no change."));
        form.Add(BrokerField.Password("Key passphrase", "", "Kept on this computer only. Empty: no change."));
        form.Add(BrokerField.Choice("Jump host", [NoChange, NoJump, .. jumps.Select(j => j.Name)]));
        var auth = () => HostDialogViewModel.AuthChoices.FirstOrDefault(c => c.Label == form.Value("Sign in with"))?.Value;
        form.Validate = f => auth() == SshAuthKind.PrivateKey && f.Value("Private key file").Trim().Length == 0 ? "Pick the private key file." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;

        var (user, key, kind, jump) = (form.Value("User").Trim(), form.Value("Private key file").Trim(), auth(), form.Value("Jump host"));
        var (password, passphrase) = (form.Value("Password"), form.Value("Key passphrase"));
        if (password.Length > 0 || passphrase.Length > 0)
        {
            foreach (var h in hosts)
            {
                if (password.Length > 0) Owner.State.Set(h.Id, PasswordKey, password, secret: true);
                if (passphrase.Length > 0) Owner.State.Set(h.Id, PassphraseKey, passphrase, secret: true);
            }
            Owner.SaveState();
        }
        var via = jumps.FirstOrDefault(j => j.Name == jump);
        await UpdateHostsAsync(hosts, h =>
        {
            if (user.Length > 0) h.User = user;
            if (kind is { } k)
            {
                h.Auth = k;
                h.KeyPath = k == SshAuthKind.PrivateKey ? key : null;
            }
            else if (key.Length > 0 && h.Auth == SshAuthKind.PrivateKey) h.KeyPath = key;
            if (jump == NoJump) h.JumpHosts = [];
            else if (via is not null) h.JumpHosts = [via.Id];
        }, $"Sign-in of {Count(hosts)}");
    }

    static string Count(IReadOnlyCollection<HostModel> hosts) => hosts.Count == 1 ? hosts.First().Name : $"{hosts.Count} hosts";
}
