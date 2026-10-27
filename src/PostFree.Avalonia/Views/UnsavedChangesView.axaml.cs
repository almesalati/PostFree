using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A collection header row in the flattened Unsaved changes list (WPF grouped the list with a GroupStyle).</summary>
public sealed record UnsavedChangesGroup(string Name);

/// <summary>Unsaved changes list. Host it docked (DataContext = new UnsavedChangesViewModel(workspace)) or in <see cref="CreateWindow"/>.</summary>
public partial class UnsavedChangesView : UserControl
{
    static readonly TimeSpan TimesInterval = TimeSpan.FromSeconds(30);
    IDisposable? _times;
    UnsavedChangesViewModel? _vm;

    public UnsavedChangesView()
    {
        InitializeComponent();
        // Header rows are labels: not selectable, focusable or reachable with the arrow keys.
        List.ContainerPrepared += (_, e) =>
        {
            var header = e.Container.DataContext is UnsavedChangesGroup;
            e.Container.Classes.Set("groupHeader", header);
            e.Container.IsEnabled = !header;
            e.Container.Focusable = !header;
        };
    }

    UnsavedChangesViewModel? ViewModel => DataContext as UnsavedChangesViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree()) Listen(ViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Listen(ViewModel);
        _times = Ui.StartTimer(TimesInterval, () => ViewModel?.RefreshTimes(), UiPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Listen(null);
        _times?.Dispose();
        _times = null;
    }

    /// <summary>Follows the view-model's rows only while shown, so the view-model never keeps a closed panel alive.</summary>
    void Listen(UnsavedChangesViewModel? vm)
    {
        if (_vm is not null) _vm.Rows.CollectionChanged -= OnRowsChanged;
        _vm = vm;
        if (vm is not null) vm.Rows.CollectionChanged += OnRowsChanged;
        OnRowsChanged(null, null);
    }

    // NOTE: rebuilds the whole flat list on every change; fine for the handful of dirty tabs a workspace has. Upgrade path:
    // a shared header + draft row list in UnsavedChangesViewModel (WPF can bind it too), updated incrementally.
    void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs? e) =>
        List.ItemsSource = _vm is null ? null : Flatten(_vm.Rows);

    /// <summary>Rows grouped by collection, groups in order of first appearance (as WPF's PropertyGroupDescription), each under a header row.</summary>
    internal static List<object> Flatten(IEnumerable<DraftItemViewModel> rows) =>
        [.. rows.GroupBy(r => r.Collection).SelectMany(g => g.Cast<object>().Prepend(new UnsavedChangesGroup(g.Key)))];

    void Row_DoubleTapped(object? sender, TappedEventArgs e) =>
        ViewModel?.OpenCommand.Execute((sender as Control)?.DataContext as DraftItemViewModel);

    /// <summary>A tool window hosting the panel; Ui.Show sets its DataContext and owner.</summary>
    // NOTE: plain system title bar rather than the main window's extended client area; enough for a tool window.
    public static Window CreateWindow() => new()
    {
        Title = "Unsaved changes",
        Width = 460,
        Height = 560,
        Content = new UnsavedChangesView(),
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
    };
}
