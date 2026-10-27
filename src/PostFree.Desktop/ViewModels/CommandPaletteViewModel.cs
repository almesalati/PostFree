using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

public enum PaletteMode { Requests, Commands, Environments, Collections }

/// <param name="Badge">Method badge (requests), else empty.</param>
/// <param name="Detail">Folder path (requests) or menu (commands).</param>
/// <param name="Hint">Right-aligned: URL (requests), shortcut (commands), "active" (environments).</param>
public sealed record PaletteItem(string Title, string Detail, string Badge, string Hint, string? Icon, object Payload);

/// <summary>
/// Quick open (Ctrl+P, fuzzy over request name / method / URL), the command palette (Ctrl+Shift+P, or "&gt;" in quick open; built
/// from the shell's command registry), the environment switcher (Ctrl+E) and the sidebar's collection switcher.
/// </summary>
public sealed partial class CommandPaletteViewModel(MainViewModel main) : ObservableObject
{
    const int MaxResults = 500, MaxRecentCommands = 8;

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial PaletteMode Mode { get; private set; }
    [ObservableProperty] public partial string Query { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<PaletteItem> Items { get; private set; } = [];
    [ObservableProperty] public partial PaletteItem? Selected { get; set; }
    /// <summary>Footer key hints for the effective mode (Ctrl+Enter only where it does something: request quick open).</summary>
    [ObservableProperty] public partial string Footer { get; private set; } = "";

    public string Placeholder => Mode switch
    {
        PaletteMode.Commands => "Type a command…",
        PaletteMode.Environments => "Switch environment…",
        PaletteMode.Collections => "Switch collection…",
        _ => "Search requests by name, method or URL…  (type > for commands)",
    };

    public void Open(PaletteMode mode)
    {
        Mode = mode;
        OnPropertyChanged(nameof(Placeholder));
        Query = "";
        Refresh();
        IsOpen = true;
    }

    partial void OnQueryChanged(string value) => Refresh();

    void Refresh()
    {
        var t = Perf.Now;
        var query = Query.Trim();
        var mode = Mode;
        if (mode == PaletteMode.Requests && query.StartsWith('>')) (mode, query) = (PaletteMode.Commands, query[1..].TrimStart());
        Items = mode switch
        {
            PaletteMode.Commands => Commands(query),
            PaletteMode.Environments => Environments(query),
            PaletteMode.Collections => Collections(query),
            _ => Requests(query),
        };
        Selected = Items.FirstOrDefault();
        // NOTE: Ctrl+Enter (Cmd on macOS) is the palette's own fixed modifier+Enter, not a registry shortcut, so it isn't rebindable here.
        Footer = mode switch
        {
            PaletteMode.Requests => "↑↓ navigate   Enter open   Ctrl+Enter open and send   Esc close",
            PaletteMode.Commands => "↑↓ navigate   Enter run   Esc close",
            _ => "↑↓ navigate   Enter switch   Esc close",
        };
        Perf.Log("palette filter", t);
    }

    static List<PaletteItem> Rank(IEnumerable<(PaletteItem Item, int Score)> scored) =>
        [.. scored.Where(s => s.Score >= 0).OrderByDescending(s => s.Score).Take(MaxResults).Select(s => s.Item)];

    List<PaletteItem> Requests(string query)
    {
        if (main.Workspace is not { } ws) return [];
        var requests = ws.Workspace.AllItems().OfType<RequestItem>();
        if (query.Length == 0)
        {
            // Open tabs first (most recent first), then everything in tree order.
            var open = main.RecentTabs.Select(t => t.Item).OfType<RequestItem>().ToList();
            return [.. open.Concat(requests.Except(open)).Take(MaxResults).Select(ToItem)];
        }
        return Rank(requests.Select(r =>
        {
            var badge = Badge(r.Kind, r.Method);
            var score = Math.Max(Math.Max(Bonus(Score(query, r.Name)), Score(query, $"{badge} {r.Name}")), Score(query, r.Url));
            return (ToItem(r), score);
        }));
    }

    static PaletteItem ToItem(RequestItem r) => new(r.Name, string.Join(" / ", r.Chain().SkipLast(1).Select(i => i.Name)),
        Badge(r.Kind, r.Method), r.Url, null, r);

    List<PaletteItem> Commands(string query)
    {
        var commands = main.Commands.Where(c => c is { IsSeparator: false, InPalette: true } && c.IsVisible?.Invoke() != false)
            .SelectMany(c => c.Items is { } items ? items() : [c])
            .Where(c => c.Command is not null);
        var recent = AppSettings.Current?.RecentCommands ?? [];
        return Rank(commands.Select(c =>
        {
            // Empty query: recently run commands first (most recent on top), then the registry order.
            // With a query: recency only breaks ties between equally good matches.
            var age = recent.IndexOf(c.Path);
            var recency = age < 0 ? 0 : MaxRecentCommands - age;
            var item = new PaletteItem(c.Title, age < 0 ? c.Menu.Replace("/", " › ") : $"Recent · {c.Menu.Replace("/", " › ")}", "", c.Gesture, c.Icon, c);
            var score = query.Length == 0 ? 0 : Math.Max(Bonus(Score(query, c.Title)), Score(query, $"{c.Menu} {c.Title}"));
            return (item, score < 0 ? score : score * (MaxRecentCommands + 1) + recency);
        }));
    }

    List<PaletteItem> Environments(string query)
    {
        if (main.Workspace is not { } ws) return [];
        return Rank(ws.EnvironmentOptions.Select(e => (
            new PaletteItem(e.Name, $"{e.Variables.Count} variable(s)", "", e == ws.SelectedEnvironment ? "active" : "", "Globe24", e),
            Score(query, e.Name))));
    }

    List<PaletteItem> Collections(string query)
    {
        if (main.Workspace is not { } ws) return [];
        var sidebar = ws.Sidebar;
        var active = sidebar.ActiveFolder;
        return Rank(ws.Workspace.Collections
            .Select(c => (new PaletteItem(c.Name, SidebarViewModel.RequestsText(SidebarViewModel.CountRequests(c)), "", c == active ? "active" : "", "Album24", c),
                Score(query, c.Name)))
            .Append((new PaletteItem("All collections", "Show every collection in the sidebar", "", sidebar.ShowAll ? "active" : "", "Album24",
                SidebarViewModel.AllCollections), Score(query, "All collections"))));
    }

    /// <summary>Method badge text: "WS", "GQL", "gRPC", else the HTTP method ("DEL" for DELETE).</summary>
    public static string Badge(RequestKind kind, string method) => kind switch
    {
        RequestKind.WebSocket => "WS",
        RequestKind.GraphQL => "GQL",
        RequestKind.Grpc => "gRPC",
        _ => method.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ? "DEL" : method.ToUpperInvariant(),
    };

    static int Score(string query, string text) => FuzzyMatch.Score(query, text);

    /// <summary>A match on the name alone ranks above one that needed the method or path.</summary>
    static int Bonus(int score) => score < 0 ? score : score + 10;

    /// <summary>Enter: open / run / switch. <paramref name="alternate"/> (Ctrl+Enter) also sends an opened request.</summary>
    public void Accept(bool alternate)
    {
        if (Selected is not { } item) return;
        IsOpen = false;
        // After the overlay closed and focus went back, so dialogs and editors take focus normally.
        Ui.Post(() =>
        {
            switch (item.Payload)
            {
                case RequestItem r when main.Workspace is { } ws:
                    ws.Open(r);
                    if (alternate) (ws.SelectedTab as RequestTabViewModel)?.ExecutePrimary();
                    break;
                case ShellCommand { Command: { } command } c when command.CanExecute(c.Parameter):
                    Remember(c);
                    command.Execute(c.Parameter);
                    break;
                case EnvironmentModel env when main.Workspace is { } ws:
                    ws.SelectedEnvironment = env;
                    break;
                case Folder { Parent: null } collection when main.Workspace is { } ws:
                    ws.Sidebar.SelectCollection(collection);
                    break;
                case var all when all == SidebarViewModel.AllCollections && main.Workspace is { } ws:
                    ws.Sidebar.SelectCollection(null);
                    break;
            }
        }, UiPriority.Input);
    }

    /// <summary>
    /// <paramref name="command"/>'s command, recording each run in the recent list: menus and key bindings use this, so commands
    /// run from anywhere show up first in the palette.
    /// </summary>
    public static ICommand Tracked(ShellCommand command) => new TrackedCommand(command);

    sealed class TrackedCommand(ShellCommand c) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add => c.Command!.CanExecuteChanged += value;
            remove => c.Command!.CanExecuteChanged -= value;
        }

        public bool CanExecute(object? parameter) => c.Command!.CanExecute(parameter);

        public void Execute(object? parameter)
        {
            Remember(c);
            c.Command!.Execute(parameter);
        }
    }

    static void Remember(ShellCommand command)
    {
        if (AppSettings.Current is not { } settings) return;
        var recent = settings.RecentCommands;
        if (recent.Count > 0 && recent[0] == command.Path) return; // repeated shortcuts (Ctrl+S, Ctrl+Enter): nothing to save
        recent.Remove(command.Path);
        recent.Insert(0, command.Path);
        if (recent.Count > MaxRecentCommands) recent.RemoveRange(MaxRecentCommands, recent.Count - MaxRecentCommands);
        settings.Save();
    }

    public void Move(int delta)
    {
        if (Items.Count == 0) return;
        var index = Selected is null ? -1 : IndexOf(Selected);
        Selected = Items[Math.Clamp(index + delta, 0, Items.Count - 1)];
    }

    int IndexOf(PaletteItem item)
    {
        for (var i = 0; i < Items.Count; i++) if (ReferenceEquals(Items[i], item)) return i;
        return -1;
    }
}
