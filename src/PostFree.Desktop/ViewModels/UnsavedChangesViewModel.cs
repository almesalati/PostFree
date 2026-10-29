using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The Unsaved changes panel (and the close prompt's list): one row per dirty tab, kept in step with
/// <see cref="WorkspaceViewModel.DirtyTabs"/> through a weak subscription, so a closed panel doesn't stay alive.
/// </summary>
public sealed partial class UnsavedChangesViewModel : ObservableObject
{
    /// <param name="checkable">Close prompt: rows carry a checkbox and the list is a snapshot of the current drafts.</param>
    public UnsavedChangesViewModel(WorkspaceViewModel owner, bool checkable = false)
    {
        Owner = owner;
        IsCheckable = checkable;
        foreach (var tab in owner.DirtyTabs) Rows.Add(new DraftItemViewModel(tab));
        if (!checkable) ListenWeakly(owner.DirtyTabs, new WeakReference<UnsavedChangesViewModel>(this));
        Rows.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRows));
            OnPropertyChanged(nameof(Summary));
        };
    }

    public WorkspaceViewModel Owner { get; }
    public bool IsCheckable { get; }
    public ObservableCollection<DraftItemViewModel> Rows { get; } = [];
    public bool HasRows => Rows.Count > 0;
    public string Summary => Rows.Count == 1 ? "1 unsaved item" : $"{Rows.Count} unsaved items";

    /// <summary>The workspace's list outlives every panel: a panel nobody shows any more is collected, then unsubscribed.</summary>
    static void ListenWeakly(INotifyCollectionChanged tabs, WeakReference<UnsavedChangesViewModel> panel)
    {
        NotifyCollectionChangedEventHandler? handler = null;
        handler = (s, e) =>
        {
            if (panel.TryGetTarget(out var vm)) vm.OnDirtyTabsChanged(s, e);
            else tabs.CollectionChanged -= handler;
        };
        tabs.CollectionChanged += handler;
    }

    void OnDirtyTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            Rows.Clear();
            foreach (var tab in Owner.DirtyTabs) Rows.Add(new DraftItemViewModel(tab));
            return;
        }
        foreach (TabViewModel tab in e.OldItems ?? Array.Empty<TabViewModel>())
            if (Rows.FirstOrDefault(r => r.Tab == tab) is { } row) Rows.Remove(row);
        foreach (TabViewModel tab in e.NewItems ?? Array.Empty<TabViewModel>()) Rows.Add(new DraftItemViewModel(tab));
    }

    /// <summary>Refreshes the "edited 3m ago" labels and method badges (called on a slow timer while the panel is shown).</summary>
    public void RefreshTimes()
    {
        foreach (var row in Rows) row.Refresh();
    }

    [RelayCommand] void Save(DraftItemViewModel? row) => row?.Tab.Save();
    [RelayCommand] void Discard(DraftItemViewModel? row) => Owner.Discard(row?.Tab);
    [RelayCommand] void ShowDiff(DraftItemViewModel? row) => row?.Tab.CompareCommand.Execute(null);

    /// <summary>Double-click: bring the tab to the front.</summary>
    [RelayCommand]
    void Open(DraftItemViewModel? row)
    {
        if (row is not null) Owner.SelectedTab = row.Tab;
    }
}

/// <summary>One unsaved tab: method badge, name, where it lives, how long it has been dirty, and any remote conflict.</summary>
public sealed partial class DraftItemViewModel(TabViewModel tab) : ObservableObject
{
    public TabViewModel Tab { get; } = tab;

    /// <summary>Close prompt only: save this one.</summary>
    [ObservableProperty] public partial bool IsChecked { get; set; } = true;

    TreeItem? Item => Tab.Item as TreeItem;

    /// <summary>Group header: the item's collection.</summary>
    public string Collection => Tab switch
    {
        EnvironmentsTabViewModel => "Environments",
        _ => Item?.Collection.Name ?? "",
    };

    /// <summary>Folders between the collection and the item ("Users / Admin"); empty at the collection's top level.</summary>
    public string Location => Item is { } item ? string.Join(" / ", item.Chain().Skip(1).SkipLast(1).Select(i => i.Name)) : "";

    public string Badge => Tab switch
    {
        RequestTabViewModel r => r.Kind switch
        {
            RequestKind.WebSocket => "WS",
            RequestKind.GraphQL => "GQL",
            RequestKind.Grpc => "gRPC",
            RequestKind.Sse => "SSE",
            RequestKind.SocketIo => "SIO",
            RequestKind.Mqtt => "MQTT",
            _ => r.Method.Trim().ToUpperInvariant() is "DELETE" ? "DEL" : r.Method.Trim().ToUpperInvariant(),
        },
        FolderTabViewModel { IsCollection: true } => "COLL",
        FolderTabViewModel => "DIR",
        _ => "ENV",
    };

    public bool CanDiff => Tab.Item is not null;

    /// <summary>"Users / Admin · edited 3m ago".</summary>
    public string Detail => Location.Length > 0 ? $"{Location} · {EditedAgo}" : EditedAgo;

    public string EditedAgo => Tab.Owner.DirtySince(Tab) is { } since ? $"edited {Ago(DateTime.Now - since)}" : "restored draft";

    static string Ago(TimeSpan span) => span switch
    {
        { TotalMinutes: < 1 } => "just now",
        { TotalHours: < 1 } => $"{(int)span.TotalMinutes}m ago",
        { TotalDays: < 1 } => $"{(int)span.TotalHours}h ago",
        _ => $"{(int)span.TotalDays}d ago",
    };

    public void Refresh()
    {
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(Badge));
    }
}
