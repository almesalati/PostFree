using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.Shortcuts;

namespace PostFree.Desktop.Views;

/// <summary>One area of the cheat sheet (WPF groups with a GroupStyle; here the groups are rows of their own).</summary>
public sealed record ShortcutGroup(string Area, IReadOnlyList<Shortcut> Items);

/// <summary>F1: every shortcut in <see cref="AppShortcuts.All"/>, grouped by area, with a filter. One modeless instance.</summary>
public partial class ShellCheatSheetWindow : Window
{
    static ShellCheatSheetWindow? _open;
    readonly Shortcut[] _all = [.. AppShortcuts.All]; // read per window: plugins' shortcuts are known only after startup

    public ShellCheatSheetWindow()
    {
        InitializeComponent();
        if (OperatingSystem.IsMacOS()) TitleBarContent.Margin = new(78, 0, 0, 0); // keep the traffic lights' inset free
        Filter.TextChanged += (_, _) => ApplyFilter(Filter.Text);
        void Rebound() => ApplyFilter(Filter.Text); // rebuilt rows read the new keys
        AppShortcuts.KeysChanged += Rebound;
        Closed += (_, _) => AppShortcuts.KeysChanged -= Rebound;
        AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } }, RoutingStrategies.Tunnel);
        Opened += (_, _) => Filter.Focus();
        Closing += (_, _) => Owner?.Activate();
        ApplyFilter("");
    }

    /// <summary>Opens the cheat sheet over the main window, or brings the open one to the front.</summary>
    public static void ShowSingle()
    {
        if (_open is not null) { _open.Activate(); return; }
        _open = new ShellCheatSheetWindow();
        _open.Closed += (_, _) => _open = null;
        if ((Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is { } owner) _open.Show(owner);
        else _open.Show();
    }

    void ApplyFilter(string? filter)
    {
        var text = filter?.Trim() ?? "";
        bool Matches(Shortcut s) => text.Length == 0
            || s.Action.Contains(text, StringComparison.OrdinalIgnoreCase) || s.Area.Contains(text, StringComparison.OrdinalIgnoreCase)
            || ShortcutText.Display(s.Keys).Contains(text, StringComparison.OrdinalIgnoreCase);
        List<ShortcutGroup> groups = [.. _all.Where(Matches).GroupBy(s => s.Area).Select(g => new ShortcutGroup(g.Key, [.. g]))];
        List.ItemsSource = groups;
        Empty.IsVisible = groups.Count == 0;
    }
}
