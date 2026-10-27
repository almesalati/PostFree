using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Modeless server administration window for <see cref="ServerAdminViewModel"/>. The left rail picks the section; the code-behind
/// only maps the rail to <see cref="ServerAdminViewModel.Section"/> and moves focus to the first field of a section or sheet.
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
                else if (section == AdminSection.Settings) FocusLater(OpenRegistration);
            }
        };
        Closing += (_, _) => Owner?.Activate();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnViewModelChanged;
        _vm = DataContext as ServerAdminViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnViewModelChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnViewModelChanged;
        base.OnClosed(e);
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
