using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Text;
using PostFree.Core.Tools;

namespace PostFree.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>The sidebar's Developer tools pane; built the first time the pane shows, so the catalog never loads at startup.</summary>
    public ToolsPaneViewModel ToolsPane => field ??= new(this);
}

/// <summary>
/// The sidebar's Developer tools pane: every <see cref="ToolCatalog"/> tool grouped by category (collapsible headers with counts),
/// fuzzy search over names (keywords and categories match too), and a click opens the Developer tools tab on that tool. One flat
/// list of headers and tools, so the view virtualizes it.
/// </summary>
public sealed partial class ToolsPaneViewModel : ObservableObject
{
    readonly MainViewModel _main;
    readonly ToolItem[] _tools = [.. ToolCatalog.All.Select(t => new ToolItem(t))];
    readonly HashSet<string> _collapsed = [];

    public ToolsPaneViewModel(MainViewModel main)
    {
        _main = main;
        Rows = Build();
        // Lives as long as the main window (one per app), so the static event holds nothing longer than that.
        ToolsViewModel.Used += () =>
        {
            if (Search.Trim().Length == 0) Rows = Build();
        };
    }

    [ObservableProperty] public partial string Search { get; set; } = "";

    /// <summary>Group headers (<see cref="PaneGroup"/>) each followed by its <see cref="ToolItem"/>s while expanded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial ObservableCollection<object> Rows { get; private set; }

    public bool IsEmpty => Rows.Count == 0;

    partial void OnSearchChanged(string value) => Rows = Build();

    /// <summary>Categories in catalog order; while searching, the best match first, in its group and among groups. Every group shows
    /// its matches while searching, whatever was collapsed.</summary>
    ObservableCollection<object> Build()
    {
        var words = Search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hits = _tools.Select(t => (Item: t, Score: Score(words, t.Tool))).Where(h => h.Score >= 0).ToList();
        return PaneGroup.Flatten(Shortcuts(words.Length == 0).Concat(hits
            .GroupBy(h => h.Item.Category)
            .OrderByDescending(g => g.Max(h => h.Score))
            .ThenBy(g => CategoryIndex(g.Key))
            .Select(g => new PaneGroup(g.Key, ToolCatalog.CategoryIcon(g.Key), [.. g.OrderByDescending(h => h.Score).Select(h => h.Item)],
                words.Length > 0 || !_collapsed.Contains(g.Key)))));
    }

    /// <summary>Above the categories (not while searching): the pinned tools, then the recent ones not pinned.</summary>
    IEnumerable<PaneGroup> Shortcuts(bool show)
    {
        if (!show || AppSettings.Current is not { } settings) yield break;
        var byId = ToolCatalog.All.ToDictionary(t => t.Id, StringComparer.Ordinal);
        List<object> pinned = [.. settings.ToolFavorites.Where(byId.ContainsKey).Select(id => new ToolItem(byId[id]) { IsFavorite = true })];
        List<object> recent = [.. settings.RecentTools.Where(id => byId.ContainsKey(id) && !settings.ToolFavorites.Contains(id)).Select(id => new ToolItem(byId[id]))];
        if (pinned.Count > 0) yield return new PaneGroup(PinnedGroup, "Pin", pinned, !_collapsed.Contains(PinnedGroup));
        if (recent.Count > 0) yield return new PaneGroup(RecentGroup, "History", recent, !_collapsed.Contains(RecentGroup));
    }

    const string PinnedGroup = "Pinned", RecentGroup = "Recent";

    static int CategoryIndex(string category)
    {
        for (var i = 0; i < ToolCatalog.Categories.Count; i++) if (ToolCatalog.Categories[i].Name == category) return i;
        return int.MaxValue;
    }

    /// <summary>Every word must match: fuzzily in the name, or as a substring of the keywords or category (ranked below a name match).
    /// -1 when one doesn't; 0 for no words.</summary>
    internal static int Score(string[] words, DevTool tool)
    {
        var total = 0;
        foreach (var word in words)
        {
            var score = Math.Max(FuzzyMatch.Score(word, tool.Name),
                tool.Keywords.Contains(word, StringComparison.OrdinalIgnoreCase) || tool.Category.Contains(word, StringComparison.OrdinalIgnoreCase) ? 50 : -1);
            if (score < 0) return -1;
            total += score;
        }
        return total;
    }

    [RelayCommand]
    void Toggle(PaneGroup? group)
    {
        if (group is null) return;
        group.Toggle(Rows);
        // A group collapsed while searching stays as it was once the search clears.
        if (Search.Trim().Length > 0) return;
        if (group.IsExpanded) _collapsed.Remove(group.Name);
        else _collapsed.Add(group.Name);
    }

    /// <summary>Opens (or focuses) the Developer tools tab on <paramref name="item"/>.</summary>
    [RelayCommand]
    void Open(ToolItem? item)
    {
        if (item is null) return;
        _main.OpenToolsCommand.Execute(item.Tool.Id);
        if (AppSettings.Current is { } settings) ToolsViewModel.Use(settings, item.Tool.Id);
    }

    [RelayCommand] void ClearSearch() => Search = "";
}

/// <summary>
/// A collapsible group of a sidebar pane's flat list (a tool category, a device kind): a header row whose <see cref="Items"/>
/// follow it in the list while it is expanded. Toggling inserts or removes only its own rows.
/// </summary>
public sealed partial class PaneGroup(string name, string icon, IReadOnlyList<object> items, bool isExpanded) : ObservableObject
{
    public string Name { get; } = name;
    /// <summary>A Fluent icon name ("Code", "Router").</summary>
    public string Icon { get; } = icon;
    /// <summary>What the group stands for, for its look (a device kind: the map's colour); null for none.</summary>
    public object? Tag { get; init; }
    public IReadOnlyList<object> Items { get; } = items;
    public string Count { get; } = items.Count.ToString(CultureInfo.CurrentCulture);
    [ObservableProperty] public partial bool IsExpanded { get; private set; } = isExpanded;

    public static ObservableCollection<object> Flatten(IEnumerable<PaneGroup> groups)
    {
        List<object> rows = [];
        foreach (var g in groups)
        {
            rows.Add(g);
            if (g.IsExpanded) rows.AddRange(g.Items);
        }
        return new(rows);
    }

    public void Toggle(ObservableCollection<object> rows)
    {
        var at = rows.IndexOf(this);
        if (at < 0) return;
        if (IsExpanded)
            for (var i = 0; i < Items.Count; i++) rows.RemoveAt(at + 1);
        else
            for (var i = 0; i < Items.Count; i++) rows.Insert(at + 1 + i, Items[i]);
        IsExpanded = !IsExpanded;
    }
}
