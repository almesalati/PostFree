using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Status bar: sync, branch picker, account, realtime and server problems on the left; drafts, zoom and environment on the right.</summary>
public partial class ShellStatusBar : UserControl
{
    public static readonly IValueConverter NonZero = new FuncValueConverter<int, bool>(n => n != 0);
    public static readonly IValueConverter NotOne = new FuncValueConverter<double, bool>(z => Math.Abs(z - 1) > 0.001);

    public ShellStatusBar()
    {
        InitializeComponent();
        if (BranchButton.Flyout is { } flyout)
        {
            flyout.Opened += (_, _) => Picker.Open(_newBranch);
            flyout.Closed += (_, _) => _newBranch = false;
        }
        Picker.DataContextChanged += (_, _) =>
        {
            if (_picker is not null) _picker.CloseRequested -= HidePicker;
            _picker = Picker.DataContext as BranchPickerViewModel;
            if (_picker is not null) _picker.CloseRequested += HidePicker;
        };
    }

    bool _newBranch;
    BranchPickerViewModel? _picker;

    void HidePicker() => BranchButton.Flyout?.Hide();

    /// <summary>Palette / shortcut: opens the branch picker (<paramref name="newBranch"/>: on New branch).</summary>
    public void OpenBranchPicker(bool newBranch)
    {
        if (!BranchButton.IsEffectivelyEnabled || !BranchButton.IsEffectivelyVisible) return;
        _newBranch = newBranch;
        BranchButton.Flyout?.ShowAt(BranchButton);
    }

    MainViewModel? Main => DataContext as MainViewModel;

    /// <summary>Called once, after plugin contributions are added. With no item this adds nothing to the bar.</summary>
    public void AddPluginItems()
    {
        if (Main is { PluginStatusItems.Count: > 0 }) RightItems.Children.Insert(0, new PluginStatusItemsView());
    }

    /// <summary>Local only: Server workspaces (to publish it); otherwise sync now (conflicts open the conflict window).</summary>
    void Sync_Click(object? sender, RoutedEventArgs e)
    {
        if (Main is not { } main) return;
        if (main.SyncState == SyncState.LocalOnly) main.OpenServerWorkspacesCommand.Execute(null);
        else main.SyncNowCommand.Execute(null);
    }

    /// <summary>Signed out: sign in; signed in: the server's workspaces.</summary>
    void Account_Click(object? sender, RoutedEventArgs e)
    {
        if (Main is not { } main) return;
        if (main.Session.IsSignedIn) main.OpenServerWorkspacesCommand.Execute(null);
        else main.SignInCommand.Execute(null);
    }
}
