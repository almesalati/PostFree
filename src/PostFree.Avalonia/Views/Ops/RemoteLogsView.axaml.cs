using Avalonia.Controls;
using Avalonia.Input;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The log view (<see cref="RemoteLogsTabViewModel"/>): scrolls to new lines while following, to a jumped-to line, Ctrl+F searches, End follows.</summary>
public partial class RemoteLogsView : UserControl
{
    RemoteLogsTabViewModel? _vm;
    bool _scrollQueued;

    public RemoteLogsView()
    {
        FocusSearchCommand = new RelayCommand(() => SearchBox.Focus());
        InitializeComponent();
        LogList.KeyDown += (_, e) =>
        {
            if (e.Key == Key.End && _vm is { } vm)
            {
                vm.IsFollowing = true;
                ScrollToEnd();
            }
        };
    }

    public IRelayCommand FocusSearchCommand { get; }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Appended -= OnAppended;
            _vm.ScrollRequested -= OnScrollRequested;
        }
        _vm = DataContext as RemoteLogsTabViewModel;
        if (_vm is null) return;
        _vm.Appended += OnAppended;
        _vm.ScrollRequested += OnScrollRequested;
    }

    void OnAppended()
    {
        if (_vm is { IsFollowing: true }) ScrollToEnd();
    }

    /// <summary>Once per frame however many batches arrive.</summary>
    void ScrollToEnd()
    {
        if (_scrollQueued) return;
        _scrollQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _scrollQueued = false;
            if (LogList.ItemCount > 0) LogList.ScrollIntoView(LogList.ItemCount - 1);
        }, Avalonia.Threading.DispatcherPriority.Render);
    }

    void OnScrollRequested(RemoteLogRow row) => LogList.ScrollIntoView(row);
}
