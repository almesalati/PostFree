using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class TerminalTabView : UserControl
{
    public TerminalTabView()
    {
        InitializeComponent();
        Terminal.GridSizeChanged += (columns, rows) => (DataContext as TerminalTabViewModel)?.SetSize(columns, rows);
        Terminal.FindRequested += OpenFind;
        Terminal.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => Terminal.Focus(), DispatcherPriority.Loaded);

        CopyItem.InputGesture = ShortcutKeys.Gesture(AppShortcuts.TerminalCopy);
        PasteItem.InputGesture = ShortcutKeys.Gesture(AppShortcuts.TerminalPaste);
        SelectAllItem.InputGesture = ShortcutKeys.Gesture(AppShortcuts.TerminalSelectAll);
        FindItem.InputGesture = ShortcutKeys.Gesture(AppShortcuts.TerminalFind);
        CopyItem.Click += (_, _) => _ = Terminal.CopyAsync();
        PasteItem.Click += (_, _) => _ = Terminal.PasteAsync();
        SelectAllItem.Click += (_, _) => Terminal.SelectAll();
        FindItem.Click += (_, _) => OpenFind();
        ClearItem.Click += (_, _) => Terminal.ClearHistory();
        Terminal.ContextMenu!.Opening += (_, _) =>
        {
            CopyItem.IsEnabled = Terminal.HasSelection;
            FillSnippets();
        };

        FindBox.AddHandler(KeyDownEvent, OnFindKey, RoutingStrategies.Tunnel);
        FindBox.TextChanged += (_, _) =>
        {
            Terminal.ClearFind();
            _ = FindAsync(backwards: true);
        };
        FindNext.Click += (_, _) => _ = FindAsync(backwards: false);
        FindPrevious.Click += (_, _) => _ = FindAsync(backwards: true);
        FindClose.Click += (_, _) => CloseFind();
    }

    /// <summary>The workspace's command snippets, typed into this terminal (variables resolved first).</summary>
    void FillSnippets()
    {
        SnippetsItem.Items.Clear();
        if (DataContext is not TerminalTabViewModel tab) return;
        var hosts = tab.Owner.Hosts;
        foreach (var c in HostMenus.SnippetTree(hosts.Snippets, snippet =>
                 {
                     var item = new MenuItem { Header = snippet.Name };
                     ToolTip.SetTip(item, snippet.Command);
                     item.Click += (_, _) => _ = hosts.RunSnippetAsync(snippet, tab);
                     return item;
                 }))
            SnippetsItem.Items.Add(c);
        if (SnippetsItem.Items.Count > 0) SnippetsItem.Items.Add(new Separator());
        var add = new MenuItem { Header = "New snippet…" };
        add.Click += (_, _) => _ = hosts.EditSnippetAsync(null);
        SnippetsItem.Items.Add(add);
    }

    void OpenFind()
    {
        FindBar.IsVisible = true;
        if (Terminal.HasSelection && Terminal.SelectedText() is { Length: > 0 and < 200 } selected && !selected.Contains('\n')) FindBox.Text = selected;
        FindBox.Focus();
        FindBox.SelectAll();
    }

    void CloseFind()
    {
        FindBar.IsVisible = false;
        FindStatus.Text = "";
        Terminal.ClearFind();
        Terminal.Focus();
    }

    void OnFindKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = FindAsync(backwards: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseFind();
            e.Handled = true;
        }
    }

    async Task FindAsync(bool backwards)
    {
        var query = FindBox.Text ?? "";
        var found = await Terminal.FindAsync(query, backwards);
        FindStatus.Text = found || query.Length == 0 ? "" : "No matches";
    }
}
