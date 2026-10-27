using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>One open workspace: its tree, tabs, environments and the HttpEngine (cookie jar) it owns.</summary>
public sealed partial class WorkspaceViewModel : ObservableObject
{
    /// <summary>Sentinel for "no environment" in the selector.</summary>
    public static readonly EnvironmentModel NoEnvironment = new() { Name = "No environment" };

    /// <summary>Builds the workspace from files already read by <see cref="Load"/>. Call on the UI thread.</summary>
    public WorkspaceViewModel(LoadedWorkspace loaded)
    {
        Workspace = loaded.Workspace;
        Store = new WorkspaceStore(Workspace.Root);
        State = loaded.State;
        Engine = new HttpEngine(loaded.Cookies);
        Runner = new RequestRunner(Engine);
        SelectedEnvironment = Workspace.Environments.FirstOrDefault(e => e.Id == State.ActiveEnvironmentId) ?? NoEnvironment;
        Tabs.CollectionChanged += (_, e) =>
        {
            foreach (TabViewModel t in e.OldItems ?? Array.Empty<TabViewModel>()) t.OnClosed();
            SessionChanged();
        };
        RebuildTree();
        RefreshEnvironments();
        if (loaded.Notices.Count > 0) Notice = string.Join(" ", loaded.Notices);
        RestoreSession(loaded.Session);
    }

    public Workspace Workspace { get; }
    public WorkspaceStore Store { get; }
    public HttpEngine Engine { get; }
    public RequestRunner Runner { get; }
    public string Name => Workspace.Info.Name;

    public ObservableCollection<TreeNodeViewModel> Roots { get; } = [];
    public ObservableCollection<TabViewModel> Tabs { get; } = [];
    public ObservableCollection<EnvironmentModel> EnvironmentOptions { get; } = [];

    /// <summary>Active environment and env "current values" (incl. secrets), persisted in .postfree/state.json.</summary>
    public LocalState State { get; }

    [ObservableProperty] public partial TabViewModel? SelectedTab { get; set; }
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial EnvironmentModel SelectedEnvironment { get; set; }

    /// <summary>Non-blocking message (e.g. a corrupt local file was set aside).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string Notice { get; set; } = "";

    public bool HasNotice
    {
        get => Notice.Length > 0;
        set { if (!value) Notice = ""; }
    }

    public EnvironmentModel? ActiveEnvironment => SelectedEnvironment == NoEnvironment ? null : SelectedEnvironment;

    public VariableContext CreateVariableContext(TreeItem item) =>
        VariableContext.For(Workspace, item, ActiveEnvironment,
            ActiveEnvironment is { } env ? State.CurrentValues(env.Id) : null);

    partial void OnSelectedTabChanged(TabViewModel? value)
    {
        _ = Perf.Rendered("tab switch → rendered", Perf.Now);
        SessionChanged();
    }

    public void RefreshEnvironments()
    {
        var selectedId = SelectedEnvironment.Id;
        EnvironmentOptions.Clear();
        EnvironmentOptions.Add(NoEnvironment);
        foreach (var e in Workspace.Environments) EnvironmentOptions.Add(e);
        SelectedEnvironment = EnvironmentOptions.FirstOrDefault(e => e.Id == selectedId) ?? NoEnvironment;
    }

    // ---- Search: debounced, matched off the UI thread, applied as one row list (WorkspaceViewModel.Sidebar.cs) ----

    partial void OnSearchTextChanged(string value)
    {
        ScheduleFilter(value, immediate: false);
        SessionChanged();
    }

    // ---- Tree operations ----

    void RevealAndRename(TreeItem item)
    {
        RebuildTree(item);
        if (FindNode(item) is not { } node) return;
        node.IsSelected = true;
        node.BeginRenameCommand.Execute(null);
    }

    public void NewCollection() => Try(() =>
    {
        var c = Store.CreateCollection(Workspace, "New Collection");
        Committed(c, ChangeKind.Created, "Add collection");
        RevealAndRename(c);
    });

    public void NewFolder(Folder parent) => Try(() =>
    {
        var f = Store.CreateFolder(parent, "New Folder");
        Committed(f, ChangeKind.Created, $"Add folder to {parent.Name}");
        RevealAndRename(f);
    });

    public void NewRequest(Folder parent, RequestKind kind) => Try(() =>
    {
        var req = Store.CreateRequest(parent, kind switch
        {
            RequestKind.GraphQL => "New GraphQL Request",
            RequestKind.WebSocket => "New WebSocket",
            RequestKind.Grpc => "New gRPC Request",
            _ => "New Request",
        }, kind);
        Committed(req, ChangeKind.Created, $"Add request to {parent.Name}");
        RevealAndRename(req);
        Open(req);
    });

    public void Rename(TreeNodeViewModel node, string name) => Try(() =>
    {
        Store.Rename(node.Item, name);
        Committed(node.Item, ChangeKind.Renamed, $"Rename {name}");
    });

    public void Duplicate(TreeItem item) => Try(() =>
    {
        TreeItem copy = item switch
        {
            Folder { Parent: null } c => CopyFolder(c, Store.CreateCollection(Workspace, c.Name + " Copy")),
            Folder f => CopyFolder(f, Store.CreateFolder(f.Parent!, f.Name + " Copy")),
            RequestItem r => CopyRequest(r, r.Parent!, r.Name + " Copy"),
            _ => throw new InvalidOperationException(),
        };
        Committed(copy, ChangeKind.Created, $"Duplicate {item.Name}");
        RebuildTree(copy);
    });

    Folder CopyFolder(Folder source, Folder target)
    {
        target.Description = source.Description;
        target.Auth = Clone(source.Auth);
        target.Scripts = Clone(source.Scripts);
        target.Variables = Clone(source.Variables);
        Store.Save(target);
        foreach (var sub in source.Folders) CopyFolder(sub, Store.CreateFolder(target, sub.Name));
        foreach (var req in source.Requests) CopyRequest(req, target, req.Name);
        return target;
    }

    RequestItem CopyRequest(RequestItem source, Folder parent, string name)
    {
        var created = Store.CreateRequest(parent, name, source.Kind);
        var copy = Clone(source);
        (copy.Id, copy.Name, copy.Seq, copy.Parent, copy.Path) = (created.Id, created.Name, created.Seq, parent, created.Path);
        parent.Requests[parent.Requests.IndexOf(created)] = copy;
        Store.Save(copy);
        return copy;
    }

    static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, WorkspaceStore.Json), WorkspaceStore.Json)!;

    public async Task DeleteAsync(TreeItem item)
    {
        var what = item switch { Folder { Parent: null } => "collection", Folder => "folder", _ => "request" };
        if (!await Dialogs.ConfirmAsync($"Delete {what}", $"Delete \"{item.Name}\"{(item is Folder ? " and everything in it" : "")}? This cannot be undone.", "Delete"))
            return;
        Try(() =>
        {
            Store.Delete(Workspace, item);
            Committed(item, ChangeKind.Deleted, $"Delete {item.Name}");
        });
    }

    /// <summary>
    /// Drag/drop. Dropping on a folder's body moves the item into it; dropping on a request (or the top edge of a folder,
    /// <paramref name="before"/>) places it just before the target among the target's siblings.
    /// </summary>
    public void Drop(TreeItem dragged, TreeItem target, bool before) => Try(() =>
    {
        if (dragged == target) return;
        if (dragged is Folder { Parent: null } collection)
        {
            // Collections only reorder among themselves.
            if (target is not Folder { Parent: null }) return;
            PlaceBefore(Workspace.Collections, collection, (Folder)target);
            Store.Reorder(Workspace.Collections);
        }
        else
        {
            var into = !before && target is Folder;
            var dest = into ? (Folder)target : target.Parent;
            if (dest is null) return; // "before a collection" for a non-collection: ignore
            if (dragged.Parent != dest) Store.Move(dragged, dest);
            if (!into)
            {
                switch (dragged, target)
                {
                    case (Folder f, Folder t): PlaceBefore(dest.Folders, f, t); Store.Reorder(dest.Folders); break;
                    case (RequestItem r, RequestItem t): PlaceBefore(dest.Requests, r, t); Store.Reorder(dest.Requests); break;
                }
            }
        }
        Committed(dragged, ChangeKind.Moved, $"Move {dragged.Name}");
        RebuildTree(dragged);
    });

    static void PlaceBefore<T>(List<T> list, T item, T target)
    {
        list.Remove(item);
        list.Insert(list.IndexOf(target), item);
    }

    // ---- Tabs ----

    public void Open(TreeItem item)
    {
        _ = Perf.Rendered("tab open → rendered", Perf.Now);
        var tab = Tabs.FirstOrDefault(t => t.Item is TreeItem i && i.Id == item.Id);
        if (tab is null)
        {
            tab = item switch
            {
                RequestItem r => new RequestTabViewModel(this, r),
                Folder f => new FolderTabViewModel(this, f),
                _ => throw new InvalidOperationException(),
            };
            Tabs.Add(tab);
        }
        SelectedTab = tab;
    }

    public void OpenEnvironments()
    {
        var tab = Tabs.OfType<EnvironmentsTabViewModel>().FirstOrDefault();
        if (tab is null) Tabs.Add(tab = new EnvironmentsTabViewModel(this));
        SelectedTab = tab;
    }

    public async Task CloseTabAsync(TabViewModel tab)
    {
        if (tab.IsDirty)
        {
            var save = await Dialogs.AskSaveAsync(tab.Title);
            if (save is null) return;
            if (save == true) tab.Save();
        }
        Tabs.Remove(tab);
    }

    /// <summary>
    /// A tab whose item was deleted remotely keeps its edits as a new item: in the old parent if it still exists,
    /// else the first collection, else a new "Recovered" collection.
    /// </summary>
    internal T Recreate<T>(T detached) where T : TreeItem
    {
        var parent = detached.Parent is { } p && FindItem(p.Id) is Folder live ? live : null;
        TreeItem created = detached switch
        {
            RequestItem r => Store.CreateRequest(parent ?? Workspace.Collections.FirstOrDefault() ?? Store.CreateCollection(Workspace, "Recovered"), r.Name, r.Kind),
            Folder when parent is null => Store.CreateCollection(Workspace, detached.Name),
            Folder => Store.CreateFolder(parent!, detached.Name),
            _ => throw new InvalidOperationException(),
        };
        Committed(created, ChangeKind.Created, $"Recreate {detached.Name}");
        return (T)created;
    }

    /// <summary>Store operations hit the file system; surface failures instead of crashing.</summary>
    void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _ = Dialogs.ErrorAsync(ex.Message);
        }
    }
}
