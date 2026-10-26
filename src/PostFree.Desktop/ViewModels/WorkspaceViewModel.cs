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

    public WorkspaceViewModel(Workspace workspace)
    {
        Workspace = workspace;
        Store = new WorkspaceStore(workspace.Root);
        State = LocalState.Load(workspace.Root);
        Engine = new HttpEngine(LoadCookies(workspace.Root));
        Runner = new RequestRunner(Engine);
        SelectedEnvironment = workspace.Environments.FirstOrDefault(e => e.Id == State.ActiveEnvironmentId) ?? NoEnvironment;
        Tabs.CollectionChanged += (_, e) => { foreach (TabViewModel t in e.OldItems ?? Array.Empty<TabViewModel>()) t.OnClosed(); };
        RebuildTree();
        RefreshEnvironments();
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

    public EnvironmentModel? ActiveEnvironment => SelectedEnvironment == NoEnvironment ? null : SelectedEnvironment;

    public VariableContext CreateVariableContext(TreeItem item) =>
        VariableContext.For(Workspace, item, ActiveEnvironment,
            ActiveEnvironment is { } env ? State.CurrentValues(env.Id) : null);

    partial void OnSearchTextChanged(string value)
    {
        foreach (var r in Roots) r.ApplyFilter(value.Trim());
    }

    public void RefreshEnvironments()
    {
        var selectedId = SelectedEnvironment.Id;
        EnvironmentOptions.Clear();
        EnvironmentOptions.Add(NoEnvironment);
        foreach (var e in Workspace.Environments) EnvironmentOptions.Add(e);
        SelectedEnvironment = EnvironmentOptions.FirstOrDefault(e => e.Id == selectedId) ?? NoEnvironment;
    }

    // ---- Tree ----

    /// <summary>Rebuilds the tree from the model, keeping expansion; <paramref name="reveal"/>'s ancestors get expanded.</summary>
    public void RebuildTree(TreeItem? reveal = null)
    {
        HashSet<Guid> expanded = [.. Roots.SelectMany(r => r.SelfAndDescendants()).Where(n => n.IsExpanded).Select(n => n.Item.Id)];
        if (reveal?.Parent is { } p) expanded.UnionWith(p.Chain().Select(i => i.Id));
        Roots.Clear();
        foreach (var c in Workspace.Collections) Roots.Add(BuildNode(c, expanded));
        if (SearchText.Length > 0) OnSearchTextChanged(SearchText);
        Mocks?.Refresh();
    }

    TreeNodeViewModel BuildNode(TreeItem item, HashSet<Guid> expanded)
    {
        var node = new TreeNodeViewModel(item, this) { IsExpanded = expanded.Contains(item.Id) };
        if (item is Folder f)
        {
            foreach (var sub in f.Folders) node.Children.Add(BuildNode(sub, expanded));
            foreach (var req in f.Requests) node.Children.Add(BuildNode(req, expanded));
        }
        return node;
    }

    public TreeNodeViewModel? FindNode(TreeItem item) =>
        Roots.SelectMany(r => r.SelfAndDescendants()).FirstOrDefault(n => n.Item == item);

    void RevealAndRename(TreeItem item)
    {
        RebuildTree(item);
        if (FindNode(item) is not { } node) return;
        node.IsSelected = true;
        node.BeginRenameCommand.Execute(null);
    }

    public void NewCollection() => Try(() => RevealAndRename(Store.CreateCollection(Workspace, "New Collection")), "Add collection");

    public void NewFolder(Folder parent) => Try(() => RevealAndRename(Store.CreateFolder(parent, "New Folder")), $"Add folder to {parent.Name}");

    public void NewRequest(Folder parent, RequestKind kind) => Try(() =>
    {
        var req = Store.CreateRequest(parent, kind switch
        {
            RequestKind.GraphQL => "New GraphQL Request",
            RequestKind.WebSocket => "New WebSocket",
            RequestKind.Grpc => "New gRPC Request",
            _ => "New Request",
        }, kind);
        RevealAndRename(req);
        Open(req);
    }, $"Add request to {parent.Name}");

    public void Rename(TreeNodeViewModel node, string name) => Try(() =>
    {
        Store.Rename(node.Item, name);
        node.Refresh();
        foreach (var tab in Tabs.Where(t => t.Item == node.Item)) tab.Retitle(name);
    }, $"Rename {name}");

    public void Duplicate(TreeItem item) => Try(() =>
    {
        TreeItem copy = item switch
        {
            Folder { Parent: null } c => CopyFolder(c, Store.CreateCollection(Workspace, c.Name + " Copy")),
            Folder f => CopyFolder(f, Store.CreateFolder(f.Parent!, f.Name + " Copy")),
            RequestItem r => CopyRequest(r, r.Parent!, r.Name + " Copy"),
            _ => throw new InvalidOperationException(),
        };
        RebuildTree(copy);
    }, $"Duplicate {item.Name}");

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
            var doomed = FindNode(item)?.SelfAndDescendants().Select(n => n.Item).ToHashSet() ?? [item];
            foreach (var tab in Tabs.Where(t => t.Item is TreeItem i && doomed.Contains(i)).ToList()) Tabs.Remove(tab);
            Store.Delete(Workspace, item);
            RebuildTree();
        }, $"Delete {item.Name}");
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
        RebuildTree(dragged);
    }, $"Move {dragged.Name}");

    static void PlaceBefore<T>(List<T> list, T item, T target)
    {
        list.Remove(item);
        list.Insert(list.IndexOf(target), item);
    }

    // ---- Tabs ----

    public void Open(TreeItem item)
    {
        var tab = Tabs.FirstOrDefault(t => t.Item is TreeItem i && i.Id == item.Id); // by Id: tabs survive reloads after a pull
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

    /// <summary>Store operations hit the file system; surface failures instead of crashing. Success queues an auto-commit (none for local-only state).</summary>
    void Try(Action action, string? commitMessage = null)
    {
        try
        {
            action();
            if (commitMessage is not null) Changed(commitMessage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _ = Dialogs.ErrorAsync(ex.Message);
        }
    }
}
