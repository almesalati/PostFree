using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>Command snippets (hosts/snippets/, in folders): saved commands run in a terminal or broadcast to many hosts.</summary>
public sealed partial class HostsViewModel
{
    /// <summary>The saved snippets, by folder then name (from the tree: reloaded with it on pulls and teammates' changes).</summary>
    public IReadOnlyList<HostSnippet> Snippets => Tree.Snippets;

    /// <summary>Every snippet folder ("db", "db/backups"), sorted: the dialog's choices.</summary>
    public IReadOnlyList<string> SnippetFolders() =>
        [.. Snippets.SelectMany(s => Prefixes(s.Folder)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    static IEnumerable<string> Prefixes(string folder)
    {
        for (var i = folder.IndexOf('/'); i >= 0; i = folder.IndexOf('/', i + 1)) yield return folder[..i];
        if (folder.Length > 0) yield return folder;
    }

    /// <summary>New or edit (a copy) in the snippet dialog; saved when it closes with Save. A new one starts in <paramref name="folder"/>.</summary>
    public async Task EditSnippetAsync(HostSnippet? existing, string? command = null, string? folder = null)
    {
        var vm = new SnippetDialogViewModel(existing, command, Snippets, SnippetFolders(), folder);
        if (await Ui.ShowDialogAsync(vm) != true) return;
        var snippet = vm.Result();
        await Track(Locked(() => Task.Run(() => Owner.Store.Save(snippet)), $"Save snippet {snippet.Name}"));
    }

    public async Task DeleteSnippetAsync(HostSnippet snippet)
    {
        if (!await Ui.ConfirmAsync("Delete snippet", $"Delete the snippet \"{snippet.Name}\" from the workspace?", "Delete", danger: true)) return;
        var path = snippet.Path;
        await Track(Locked(() => Task.Run(() => Owner.Store.DeleteSnippet(path)), $"Delete snippet {snippet.Name}"));
    }

    /// <summary>
    /// <paramref name="command"/> with its variables resolved as a request's are: the active environment, globals and the inventory,
    /// then one prompt for its <c>{{$prompt}}</c>s and any variable still missing. Null when the user cancelled.
    /// </summary>
    public async Task<string?> ResolveCommandAsync(string title, string command)
    {
        var vars = Variables();
        var questions = SnippetVariables.Questions(command, vars);
        if (questions.Count > 0)
        {
            if (await Owner.AskPromptsAsync(title, questions, CancellationToken.None, "Run") is not { } answers) return null;
            SnippetVariables.Apply(vars, answers);
        }
        return vars.Resolve(command);
    }

    /// <summary>The terminal a snippet goes to: the selected tab when it is one, else the last opened terminal that still runs.</summary>
    public TerminalTabViewModel? ActiveTerminal() =>
        Owner.SelectedTab as TerminalTabViewModel ?? Owner.Tabs.OfType<TerminalTabViewModel>().LastOrDefault(t => t.Session is not null && !t.HasExited);

    /// <summary>Types the snippet (resolved) into <paramref name="terminal"/> (the active one by default) and presses Enter.</summary>
    public async Task RunSnippetAsync(HostSnippet snippet, TerminalTabViewModel? terminal = null)
    {
        terminal ??= ActiveTerminal();
        if (terminal?.Session is not { HasExited: false } session)
        {
            _ = Ui.AlertAsync("Run snippet", "Open a terminal on a host first: the snippet is typed into the active terminal.");
            return;
        }
        if (await ResolveCommandAsync(snippet.Name, snippet.Command) is not { } command) return;
        session.Send(command.ReplaceLineEndings("\r") + "\r");
        Owner.SelectedTab = terminal;
    }

    [RelayCommand] Task NewSnippet() => EditSnippetAsync(null);

    /// <summary>Every snippet (with its folders) as a PostFree bundle.</summary>
    [RelayCommand] Task ExportSnippets() => Owner.ExportBundleAsync("snippets", [Owner.Store.SnippetsPath]);

    /// <summary>Export… as a PostFree bundle: the selected hosts and folders (with what is in them); passwords aren't in the files.</summary>
    [RelayCommand]
    Task ExportSelection()
    {
        var nodes = Selection.Where(n => n.Host is not null || n.Group is not null).ToList();
        var paths = nodes.Select(n => n.Host?.Path ?? n.Group!.Path).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return Owner.ExportBundleAsync(nodes is [var one] ? one.Name : "hosts", paths);
    }

    /// <summary>A new snippet in a folder (a folder submenu's New snippet here).</summary>
    [RelayCommand] Task NewSnippetIn(string? folder) => EditSnippetAsync(null, null, folder);

    [RelayCommand] Task EditSnippet(HostSnippet? s) => s is null ? Task.CompletedTask : EditSnippetAsync(s);

    [RelayCommand] Task DeleteSnippet(HostSnippet? s) => s is null ? Task.CompletedTask : DeleteSnippetAsync(s);

    [RelayCommand] Task RunSnippet(HostSnippet? s) => s is null ? Task.CompletedTask : RunSnippetAsync(s);
}

/// <summary>New / edit snippet: name, folder (a path under hosts/snippets/), command (<c>{{variables}}</c> allowed), description, labels.</summary>
public sealed partial class SnippetDialogViewModel : ObservableObject
{
    readonly HostSnippet? _existing;
    readonly IReadOnlyList<HostSnippet> _all;

    public SnippetDialogViewModel(HostSnippet? existing, string? command, IReadOnlyList<HostSnippet> all, IReadOnlyList<string>? folders = null, string? folder = null)
    {
        (_existing, _all) = (existing, all);
        Folders = folders ?? [];
        Title = existing is null ? "New snippet" : $"Edit {existing.Name}";
        Name = existing?.Name ?? "";
        Folder = existing?.Folder ?? folder ?? "";
        Command = existing?.Command ?? command ?? "";
        Description = existing?.Description ?? "";
        Labels = string.Join(", ", existing?.Labels ?? []);
    }

    public string Title { get; }
    [ObservableProperty] public partial string Name { get; set; }
    /// <summary>Where it is filed: "db/backups" (a new path makes the folders), empty for the top.</summary>
    [ObservableProperty] public partial string Folder { get; set; }
    /// <summary>The folders snippets are in now, to pick from.</summary>
    public IReadOnlyList<string> Folders { get; }
    [ObservableProperty] public partial string Command { get; set; }
    [ObservableProperty] public partial string Description { get; set; }
    /// <summary>Comma-separated.</summary>
    [ObservableProperty] public partial string Labels { get; set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    public bool Validate()
    {
        var folder = HostSnippet.CleanFolder(Folder);
        Error = Name.Trim().Length == 0 ? "Give the snippet a name."
            : Command.Trim().Length == 0 ? "Enter the command."
            : folder is null ? "Use folder names separated by /, without . or .. or characters files can't have."
            : _all.Any(s => s.Id != _existing?.Id && string.Equals(s.Folder, folder, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Name, Name.Trim(), StringComparison.OrdinalIgnoreCase)) ? $"Another snippet in this folder is called {Name.Trim()}."
            : null;
        return Error is null;
    }

    /// <summary>The snippet to save: the edited one keeps its id and file.</summary>
    public HostSnippet Result() => new()
    {
        Id = _existing?.Id ?? Guid.NewGuid(), Path = _existing?.Path ?? "", Name = Name.Trim(), Command = Command.Trim(), Folder = HostSnippet.CleanFolder(Folder) ?? "",
        Description = string.IsNullOrWhiteSpace(Description) ? null : Description.Trim(),
        Labels = [.. Labels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)],
    };
}
