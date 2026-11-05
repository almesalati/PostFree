using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Plugins;
using PostFree.Desktop.Shortcuts;

namespace PostFree.Desktop.ViewModels;

/// <summary>Plugin contributions in the shell's registries, read from manifests: no plugin code runs until one is used.</summary>
public sealed partial class MainViewModel
{
    internal const string DefaultPluginIcon = "PuzzlePiece";

    bool _pluginsAdded;

    /// <summary>The status bar's plugin items, from manifests. Set once, before the status bar asks for them; it builds nothing while this is empty.</summary>
    public IReadOnlyList<PluginStatusItem> PluginStatusItems { get; private set; } = [];

    public ExtensionsViewModel Extensions => field ??= new();

    /// <summary>The status bar's plugin commands; null while none is running, so idle there is nothing to show, bind or animate.</summary>
    [ObservableProperty] public partial PluginRunsViewModel? RunningPlugins { get; private set; }

    /// <summary>The Extensions window (modeless, one instance): Tools menu and palette.</summary>
    [RelayCommand]
    void OpenExtensions()
    {
        _ = Extensions.RefreshAsync();
        Ui.Show(Extensions);
    }

    /// <summary>Adds the active plugins' commands, panes' toggles, documents and host actions, once, after <see cref="PluginService.Ready"/>.
    /// Returns the shortcuts for the window to bind. With no plugins this is a null or empty check.</summary>
    public IReadOnlyList<(Shortcut Shortcut, ICommand Command, object? Parameter)> AddPluginContributions()
    {
        if (_pluginsAdded || PluginService.Current is not { } service) return [];
        _pluginsAdded = true;
        var active = service.Active.OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
        if (active.Count == 0) return [];
        var started = Perf.Now;

        service.Runs.Items.CollectionChanged += (_, _) => RunningPlugins = service.Runs.Items.Count > 0 ? service.Runs : null;
        Ui.GuardAgainstPluginExceptions();
        List<ShellCommand> added = [];
        List<Shortcut> keys = [];
        List<(Shortcut, ICommand, object?)> bindings = [];
        Dictionary<string, string> owners = [];
        foreach (var shortcut in AppShortcuts.All)
            foreach (var chord in AppShortcuts.Chords(shortcut.Keys))
                owners.TryAdd(chord, shortcut.Action);

        foreach (var entry in active)
        {
            var (id, manifest) = (entry.Id, entry.Manifest!);
            var menu = "Tools/" + PathSegment(manifest.Name);
            foreach (var command in manifest.Contributions.Commands)
            {
                var run = new AsyncRelayCommand(() => service.RunCommandAsync(id, command.Id), AsyncRelayCommandOptions.AllowConcurrentExecutions);
                var shortcut = ClaimShortcut(service, id, manifest.Name, command, owners);
                if (shortcut is not null)
                {
                    keys.Add(shortcut);
                    bindings.Add((shortcut, run, null));
                }
                // A title with no menu path still needs one: the menu bar splits on the first '/'.
                added.Add(new(command.Title.Contains('/') ? command.Title : $"{menu}/{command.Title}", run, shortcut, null, command.Icon ?? DefaultPluginIcon));
            }
            foreach (var document in manifest.Contributions.Documents)
                added.Add(new($"{menu}/{PathSegment(document.Title)}", OpenPluginDocumentCommand, null, (id, document), document.Icon ?? DefaultPluginIcon));
            foreach (var pane in service.Panes.Where(p => p.PluginId == id))
                added.Add(new($"View/Panels/{PathSegment(pane.Title)}", TogglePanelCommand, null, pane.ToolId, pane.Icon ?? DefaultPluginIcon)
                    { IsChecked = () => IsPanelVisible?.Invoke(pane.ToolId) == true });
            foreach (var action in manifest.Contributions.HostActions)
                HostActions.Register(new HostAction(PluginService.ToolId(id, action.Id), action.Title, action.Icon ?? DefaultPluginIcon, _ => true,
                    (_, host) => service.RunHostActionAsync(id, action.Id, host), Order: 1000));
        }

        AppShortcuts.SetPluginKeys(keys);
        // Ahead of Help, so a plugin's new top-level menu doesn't end up after it.
        var commands = (List<ShellCommand>)Commands;
        commands.InsertRange(commands.FindIndex(c => c.Path.StartsWith("Help/", StringComparison.Ordinal)), added);
        PluginStatusItems = service.StatusBarItems;
        Perf.Log("plugin contributions added (UI thread)", started);
        return bindings;
    }

    [RelayCommand]
    void OpenPluginDocument((string PluginId, PluginContribution Document) target)
    {
        if (Workspace is { } workspace) workspace.OpenPluginDocument(target.PluginId, target.Document.Id, target.Document.Title, target.Document.Icon, null);
        else Ui.Notify(PluginService.Current?.NameOf(target.PluginId) ?? "Plugin", "Open a workspace first: tabs belong to a workspace.", UiNotice.Info);
    }

    /// <summary>The shortcut for a plugin's command, or null with the reason recorded on the plugin. A built-in shortcut, or an earlier plugin's, always wins.</summary>
    static Shortcut? ClaimShortcut(PluginService service, string pluginId, string pluginName, PluginCommandContribution command, Dictionary<string, string> owners)
    {
        if (command.Shortcut is not { } declared) return null;
        var shortcut = new Shortcut(declared, $"{pluginName}: {command.TitlePath[^1]}", pluginName);
        var chords = AppShortcuts.Chords(shortcut.Keys).ToList();
        var owner = chords.Where(owners.ContainsKey).Select(c => owners[c]).FirstOrDefault();
        var problem = !Ui.IsValidShortcut(shortcut.Keys) ? "is not a key gesture"
            : !chords.All(LeavesTypingAlone) ? "needs Ctrl or Alt, or a function key, so it doesn't take keys from typing"
            : owner is not null ? $"is already \"{owner}\""
            : null;
        if (problem is not null)
        {
            service.AddShellProblem(pluginId, $"The shortcut {shortcut.Keys} of \"{command.TitlePath[^1]}\" {problem}, so it was not bound.");
            return null;
        }
        foreach (var chord in chords) owners[chord] = shortcut.Action;
        return shortcut;
    }

    static bool LeavesTypingAlone(string chord) => chord.Contains("Ctrl+", StringComparison.Ordinal) || chord.Contains("Alt+", StringComparison.Ordinal)
        || chord[(chord.LastIndexOf('+') + 1)..] is ['F', >= '1' and <= '9', ..];

    /// <summary>Paths split on '/'; a plugin's name or a pane's title is one segment.</summary>
    static string PathSegment(string text) => text.Replace('/', '∕');
}
