using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Modeless server administration window for <see cref="ServerAdminViewModel"/>. The left rail picks the section; the code-behind
/// only maps the rail to <see cref="ServerAdminViewModel.Section"/>, moves focus to the first field of a section or sheet, opens folders on double-click,
/// keeps the newest log entry in view while following, and tells the view-model when the window closed.
/// </summary>
public partial class ServerAdminWindow : Window
{
    ServerAdminViewModel? _vm;

    public ServerAdminWindow()
    {
        InitializeComponent();
        if (OperatingSystem.IsMacOS()) TitleBarContent.Margin = new(78, 0, 0, 0); // keep the traffic lights' inset free
        Nav.SelectedItem = Nav.MenuItems[0];
        Nav.SelectionChanged += (_, e) =>
        {
            if (_vm is not null && e.SelectedItem is FANavigationViewItem { Tag: string tag } && Enum.TryParse<AdminSection>(tag, out var section))
            {
                _vm.Section = section;
                if (section == AdminSection.Users) FocusLater(UserSearch);
                else if (section == AdminSection.Workspaces) FocusLater(WorkspaceList);
                else if (section == AdminSection.Logs) FocusLater(LogSearchBox);
                else if (section == AdminSection.Files) FocusLater(FileList);
                else if (section == AdminSection.Settings) FocusLater(OpenRegistration);
            }
        };
        Closing += (_, _) => Owner?.Activate();
        FileList.DoubleTapped += (_, _) => _vm?.OpenEntryCommand.Execute(_vm.SelectedFile);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) Detach(_vm);
        _vm = DataContext as ServerAdminViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelChanged;
            _vm.LogsAppended += OnLogsAppended;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_vm is not null)
        {
            Detach(_vm);
            _vm.OnClosed();
        }
        base.OnClosed(e);
    }

    void Detach(ServerAdminViewModel vm)
    {
        vm.PropertyChanged -= OnViewModelChanged;
        vm.LogsAppended -= OnLogsAppended;
    }

    /// <summary>Follow: keep the newest log entry in view (after layout, so the new rows exist).</summary>
    void OnLogsAppended()
    {
        if (_vm is not { IsFollowing: true, IsLogs: true }) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm?.LogEntries.Count is > 0 and var n) LogList.ScrollIntoView(n - 1);
        }, DispatcherPriority.Background);
    }

    void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;
        if (e.PropertyName == nameof(ServerAdminViewModel.HasResultPassword) && _vm.HasResultPassword) FocusLater(CopyResult);
        else if (e.PropertyName == nameof(ServerAdminViewModel.Sheet))
            FocusLater(_vm.Sheet switch
            {
                AdminSheet.CreateUser => SheetEmailBox,
                AdminSheet.ResetPassword => SheetPasswordBox,
                AdminSheet.DeleteWorkspace => SheetConfirmBox,
                _ => Nav,
            });
    }

    /// <summary>After the sheet or section became visible (focus on a hidden control is ignored).</summary>
    static void FocusLater(Control control) => Dispatcher.UIThread.Post(() => control.Focus(), DispatcherPriority.Background);
}
