using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Import;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>A "Move to ▸" entry: the destination folder's path and the command that moves there.</summary>
public sealed record MoveTarget(string Label, IRelayCommand Command);

/// <summary>
/// Sidebar node for a collection, folder or request. The sidebar shows a flat list of these (<see cref="SidebarViewModel.Rows"/>);
/// <see cref="Children"/> mirrors the model, <see cref="Depth"/> indents the row. Commands delegate to the owning workspace.
/// </summary>
public sealed partial class TreeNodeViewModel(TreeItem item, WorkspaceViewModel owner) : ObservableObject
{
    public TreeItem Item { get; } = item;
    public ObservableCollection<TreeNodeViewModel> Children { get; } = [];

    public bool IsFolder => Item is Folder;
    public bool IsCollection => Item is Folder { Parent: null };
    public bool IsRequest => Item is RequestItem;

    /// <summary>"collection", "folder" or "request": picks the row's context menu.</summary>
    public string Kind => Item switch { Folder { Parent: null } => "collection", Folder => "folder", _ => "request" };

    public string Badge => Item is RequestItem r ? BadgeFor(r) : "";

    public static string BadgeFor(RequestItem r) => r.Kind switch
    {
        RequestKind.WebSocket => "WS",
        RequestKind.GraphQL => "GQL",
        RequestKind.Grpc => "gRPC",
        _ => r.Method.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ? "DEL" : r.Method.ToUpperInvariant(),
    };

    /// <summary>Name, URL (requests) and location, for the row tooltip.</summary>
    public string ToolTip => string.Join("\n", new[]
    {
        Name,
        (Item as RequestItem)?.Url,
        Item.Parent is null ? null : string.Join(" / ", Item.Parent.Chain().Select(i => i.Name)),
    }.Where(s => !string.IsNullOrEmpty(s)));

    [ObservableProperty] public partial string Name { get; set; } = item.Name;

    /// <summary>What screen readers announce for the row.</summary>
    public override string ToString() => Name;
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool IsEditing { get; set; }
    [ObservableProperty] public partial string EditName { get; set; } = "";

    /// <summary>Nesting level (0 = collection); set by the sidebar when it lays out rows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Indent))]
    public partial int Depth { get; set; }

    /// <summary>Left indent in pixels.</summary>
    public double Indent => Depth * 12;

    /// <summary>Requests under a folder (all levels).</summary>
    [ObservableProperty] public partial int ItemCount { get; set; }

    /// <summary>An open tab on this item has unsaved edits.</summary>
    [ObservableProperty] public partial bool IsDirty { get; set; }

    partial void OnIsExpandedChanged(bool value)
    {
        owner.SessionChanged();
        owner.Sidebar.RowsChanged();
    }

    partial void OnIsSelectedChanged(bool value) => owner.SessionChanged();

    /// <summary>New items start in rename mode: bring the row into view.</summary>
    partial void OnIsEditingChanged(bool value)
    {
        owner.Sidebar.EditingChanged(this);
        if (value) _ = owner.Sidebar.RevealAsync(Item);
    }

    /// <summary>Where "new folder/request" and paste go when invoked on this node.</summary>
    public Folder TargetFolder => Item as Folder ?? Item.Parent!;

    public void Refresh()
    {
        Name = Item.Name;
        OnPropertyChanged(nameof(Badge));
    }

    [RelayCommand] void Open() => owner.Open(Item);

    /// <summary>
    /// There are no preview tabs: a request has at most one tab, so this is Open.
    /// </summary>
    // NOTE: if preview (italic, replaced-on-next-click) tabs are added, this is where the "pin as a new tab" goes.
    [RelayCommand] void OpenInNewTab() => owner.Open(Item);

    [RelayCommand]
    void Send()
    {
        owner.Open(Item);
        (owner.SelectedTab as RequestTabViewModel)?.ExecutePrimary();
    }

    [RelayCommand] void NewFolder() => owner.NewFolder(TargetFolder);
    [RelayCommand] void NewRequest(RequestKind kind) => owner.NewRequest(TargetFolder, kind);
    [RelayCommand] void Duplicate() => owner.Duplicate(Item);
    [RelayCommand] async Task Delete() => await owner.DeleteAsync(Item);
    [RelayCommand] Task History() => owner.ShowHistoryAsync(Item);
    [RelayCommand] void Monitor() { if (Item is Folder { Parent: null } c) MonitorsViewModel.Open(owner, c); }
    [RelayCommand] Task MockServer() => owner.GetMocks().ShowAsync();
    [RelayCommand] void ExpandAll() => owner.Sidebar.SetExpanded(this, true);
    [RelayCommand] Task CopyName() => Ui.CopyTextAsync(Item.Name);
    [RelayCommand] Task CopyId() => Ui.CopyTextAsync(Item.Id.ToString());
    [RelayCommand] Task CopyUrl() => Item is RequestItem { Url.Length: > 0 } r ? Ui.CopyTextAsync(r.Url) : Task.CompletedTask;

    /// <summary>The saved request (variables resolved) as a curl command.</summary>
    [RelayCommand] Task CopyCurl() => Item is RequestItem r ? Ui.CopyTextAsync(CurlConverter.ToCurl(r, owner.CreateVariableContext(r))) : Task.CompletedTask;

    /// <summary>The response history of a request lives in its tab's response pane.</summary>
    // NOTE: opens the request; a dedicated response-history view is owned by the response pane.
    [RelayCommand] void ResponseHistory() => owner.Open(Item);

    /// <summary>Every folder this node can move into (not itself, its descendants, or its current parent), as "Collection / Folder".</summary>
    public IReadOnlyList<MoveTarget> MoveTargets =>
        IsCollection ? [] :
        [.. owner.Workspace.AllItems().OfType<Folder>()
            .Where(f => f != Item.Parent && !f.Chain().Contains(Item))
            .Select(f => new MoveTarget(string.Join(" / ", f.Chain().Select(i => i.Name)), new RelayCommand(() => owner.Drop(Item, f, before: false))))];

    /// <summary>"Move to collection ▸": the top level of every other collection.</summary>
    public IReadOnlyList<MoveTarget> CollectionTargets =>
        IsCollection ? [] :
        [.. owner.Workspace.Collections.Where(c => c != Item.Collection)
            .Select(c => new MoveTarget(c.Name, new RelayCommand(() => owner.Drop(Item, c, before: false))))];

    [RelayCommand]
    void Run()
    {
        if (Item is Folder f) CollectionRunnerViewModel.Open(owner, f);
    }

    /// <summary>Saves the collection / folder (as saved on disk) as Postman v2.1 JSON.</summary>
    [RelayCommand]
    async Task Export()
    {
        if (Item is not Folder f) return;
        if (await Ui.PickSaveFileAsync("Export as Postman collection", $"{f.Name}.postman_collection.json", "Postman collection (*.json)|*.json") is not { } path)
            return;
        try { await File.WriteAllTextAsync(path, await Task.Run(() => PostmanConverter.ExportCollection(f))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Ui.AlertAsync("PostFree", $"Could not export: {ex.Message}");
        }
    }

    [RelayCommand]
    void BeginRename()
    {
        EditName = Name;
        IsEditing = true;
    }

    [RelayCommand]
    void CommitRename()
    {
        if (!IsEditing) return;
        IsEditing = false;
        var name = EditName.Trim();
        if (name.Length > 0 && name != Item.Name) owner.Rename(this, name);
    }

    [RelayCommand] void CancelRename() => IsEditing = false;

    public IEnumerable<TreeNodeViewModel> SelfAndDescendants() => Children.SelectMany(c => c.SelfAndDescendants()).Prepend(this);
}
