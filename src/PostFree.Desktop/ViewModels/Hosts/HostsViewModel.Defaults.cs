using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>Folder defaults: what a new host in a folder starts with, and setting them on the hosts already there.</summary>
public sealed partial class HostsViewModel
{
    /// <summary>"user deploy · port 2222 · jump bastion · labels web, nginx" (the card, the confirmation).</summary>
    public string DescribeDefaults(HostDefaults d)
    {
        List<string> facts = [];
        if (d.User is { } user) facts.Add($"user {user}");
        if (d.Port is { } port) facts.Add($"port {port}");
        if (d.Auth is { } auth) facts.Add($"sign-in {HostDialogViewModel.AuthChoices.First(c => c.Value == auth).Label}");
        if (d.KeyPath is { } key) facts.Add($"key file {key}");
        if (d.JumpHosts is { Count: > 0 } jumps) facts.Add("jump " + string.Join(" → ", jumps.Select(id => Tree.Find(id)?.Name ?? "a missing host")));
        if (d.Environment is { } env) facts.Add($"environment {env}");
        if (d.Labels is { Count: > 0 } labels) facts.Add("labels " + string.Join(", ", labels));
        return string.Join(" · ", facts);
    }

    /// <summary>The warning's sentence when the folders that stay name a deleted host in their defaults; empty when none does.</summary>
    string FoldersJumpingThrough(HashSet<Guid> ids, List<HostGroup> deleted)
    {
        List<string> folders =
        [
            .. Tree.AllGroups().Where(g => g.Defaults?.JumpHosts?.Any(ids.Contains) == true && !deleted.Any(d => IsInside(g, d))).Select(g => g.DisplayPath),
        ];
        return folders.Count == 0 ? "" : $"\n\nThe defaults of {string.Join(", ", folders.Take(5))}{(folders.Count > 5 ? ", …" : "")} name this as a jump host; new hosts there start without it.";
    }

    /// <summary>Writes a folder's defaults; every other field of the folder stays.</summary>
    public Task SaveDefaultsAsync(HostGroup folder, HostDefaults? defaults)
    {
        var copy = folder.Copy();
        copy.Defaults = defaults;
        return Track(Locked(() => Task.Run(() => Owner.Store.Save(copy, Path.GetDirectoryName(folder.Path)!)), $"Defaults of host folder {folder.Name}"));
    }

    [RelayCommand]
    async Task EditFolderDefaults(HostNode? node)
    {
        if (node?.Group is not { } folder) return;
        var vm = new FolderDefaultsViewModel(this, folder);
        if (await Ui.ShowDialogAsync(vm) == true) await SaveDefaultsAsync(folder, vm.Result());
    }

    [RelayCommand] Task ApplyFolderDefaults(HostNode? node) => node?.Group is { } folder ? ApplyDefaultsAsync(folder) : Task.CompletedTask;

    /// <summary>
    /// Sets the folder's own defaults on the hosts in it, subfolders included, after saying how many change and what. A field a nearer
    /// folder sets is left alone on that folder's hosts.
    /// </summary>
    public async Task ApplyDefaultsAsync(HostGroup folder)
    {
        if (folder.Defaults is not { IsEmpty: false } defaults) return;
        var all = AllIn(folder).ToList();
        var byId = Hosts.ToDictionary(h => h.Id);
        var find = (Guid id) => byId.GetValueOrDefault(id);
        var changing = await Task.Run(() => all.Where(h => HostDefaults.Deciding(folder, h).ApplyTo(h, find, write: false)).ToList());
        if (changing.Count == 0)
        {
            _ = Ui.AlertAsync("Folder defaults", $"The hosts in {folder.Name} already have these settings.");
            return;
        }
        var text = $"{changing.Count} of {all.Count} host{(all.Count == 1 ? "" : "s")} in {folder.Name} will change:\n\n{DescribeDefaults(defaults)}\n\n"
            + "Labels are added to the ones a host already has. A host without SSH takes only the environment and labels, and a subfolder's own defaults win for its hosts.";
        if (!await Ui.ConfirmAsync("Apply folder defaults", text, "Apply")) return;
        await UpdateHostsAsync(changing, h => HostDefaults.Deciding(folder, h).ApplyTo(h, find), $"Apply the defaults of {folder.Name} to {Count(changing)}");
    }
}

/// <summary>The Folder defaults dialog: what a new host in the folder starts with. Empty fields aren't set; there is no place for a secret.</summary>
public sealed partial class FolderDefaultsViewModel : ObservableObject
{
    readonly HostDefaults _inherited;

    public FolderDefaultsViewModel(HostsViewModel owner, HostGroup folder)
    {
        Title = $"Defaults of {folder.Name}";
        var d = folder.Defaults ?? new HostDefaults();
        _inherited = HostDefaults.For(folder.Parent);
        InheritedText = _inherited.IsEmpty ? null : $"From the folders above, unless set here: {owner.DescribeDefaults(_inherited)}";
        JumpChoices = [.. owner.Hosts.Select(h => new JumpChoice(h, $"{h.Name} ({h.Summary})"))];
        User = d.User ?? "";
        Port = d.Port?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        SelectedAuth = AuthChoices.FirstOrDefault(c => c.Value == d.Auth) ?? AuthChoices[0];
        KeyPath = d.KeyPath ?? "";
        // A host deleted since just isn't listed, and goes from the file with the next save.
        foreach (var id in d.JumpHosts ?? [])
            if (JumpChoices.FirstOrDefault(c => c.Host.Id == id) is { } c) Jumps.Add(c);
        Environment = d.Environment ?? "";
        Labels = string.Join(", ", d.Labels ?? []);
        EnvironmentSuggestions = owner.EnvironmentNames;
        LabelSuggestions = [.. owner.Chips.Where(c => !c.IsEnvironment).Select(c => c.Name)];
    }

    public string Title { get; }
    public string? InheritedText { get; }
    public bool HasInherited => InheritedText is not null;
    public IReadOnlyList<JumpChoice> JumpChoices { get; }
    public IReadOnlyList<string> EnvironmentSuggestions { get; }
    public IReadOnlyList<string> LabelSuggestions { get; }
    public System.Collections.ObjectModel.ObservableCollection<JumpChoice> Jumps { get; } = [];

    public static IReadOnlyList<HostChoice<SshAuthKind?>> AuthChoices { get; } =
        [new(null, "(not set)"), .. HostDialogViewModel.AuthChoices.Select(c => new HostChoice<SshAuthKind?>(c.Value, c.Label))];

    [ObservableProperty] public partial string User { get; set; } = "";
    [ObservableProperty] public partial string Port { get; set; } = "";
    [ObservableProperty] public partial HostChoice<SshAuthKind?>? SelectedAuth { get; set; }
    [ObservableProperty] public partial string KeyPath { get; set; } = "";
    [ObservableProperty] public partial string Environment { get; set; } = "";
    [ObservableProperty] public partial string Labels { get; set; } = "";
    [ObservableProperty] public partial JumpChoice? JumpToAdd { get; set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    [RelayCommand]
    void AddJump()
    {
        if (JumpToAdd is { } c && !Jumps.Contains(c)) Jumps.Add(c);
        JumpToAdd = null;
    }

    [RelayCommand] void RemoveJump(JumpChoice? c) { if (c is not null) Jumps.Remove(c); }

    [RelayCommand]
    async Task BrowseKey()
    {
        if (await Ui.PickOpenFileAsync("Private key", "All files|*.*") is { } path) KeyPath = path;
    }

    static int? PortOf(string text) => int.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536 ? p : null;

    public bool Validate()
    {
        Error = Port.Trim().Length > 0 && PortOf(Port) is null ? "The port must be a number from 1 to 65535."
            : SelectedAuth?.Value == SshAuthKind.PrivateKey && KeyPath.Trim().Length == 0 && _inherited.KeyPath is null ? "Pick the private key file."
            : null;
        return Error is null;
    }

    /// <summary>The defaults as filled in; null when nothing is, so the file stays as if there were none.</summary>
    public HostDefaults? Result()
    {
        static string? Blank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        List<string> labels = [.. Labels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];
        var d = new HostDefaults
        {
            User = Blank(User), Port = PortOf(Port), Auth = SelectedAuth?.Value, KeyPath = Blank(KeyPath),
            JumpHosts = Jumps.Count == 0 ? null : [.. Jumps.Select(j => j.Host.Id)],
            Environment = Blank(Environment), Labels = labels.Count == 0 ? null : labels,
        };
        return d.IsEmpty ? null : d;
    }
}
