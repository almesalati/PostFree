using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using PostFree.Desktop.Shortcuts;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.Views;

/// <summary>F1: every shortcut in <see cref="AppShortcuts.All"/>, grouped by area, with a filter. One modeless instance.</summary>
public partial class ShellCheatSheetWindow : FluentWindow
{
    static ShellCheatSheetWindow? _open;
    readonly ListCollectionView _view = new(AppShortcuts.All.ToList());

    public ShellCheatSheetWindow()
    {
        InitializeComponent();
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Shortcut.Area)));
        List.ItemsSource = _view;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Loaded += (_, _) => Filter.Focus();
    }

    public static void ShowSingle()
    {
        if (_open is not null) { _open.Activate(); return; }
        _open = new ShellCheatSheetWindow { Owner = Application.Current.MainWindow };
        _open.Closed += (_, _) => _open = null;
        _open.Show();
    }

    void Filter_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = Filter.Text.Trim();
        _view.Filter = text.Length == 0 ? null : o => o is Shortcut s
            && (s.Action.Contains(text, StringComparison.OrdinalIgnoreCase) || s.Keys.Contains(text, StringComparison.OrdinalIgnoreCase)
                || s.Area.Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        Owner?.Activate();
    }
}
