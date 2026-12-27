using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Import;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A "Move to ▸" entry: a destination folder (<see cref="Command"/>), or a folder with sub-folders, which opens a submenu ("Move
/// here", then the sub-folders). Children are built when their submenu is bound, one level at a time.
/// </summary>
public sealed class MoveTarget(string label, IRelayCommand? command, Func<IReadOnlyList<MoveTarget>>? children = null)
{
    public string Label { get; } = label;
    public IRelayCommand? Command { get; } = command;
    public IReadOnlyList<MoveTarget> Children => field ??= children?.Invoke() ?? [];
}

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
        RequestKind.Sse => "SSE",
        RequestKind.SocketIo => "SIO",
        RequestKind.Mqtt => "MQTT",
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

    /// <summary>Folder mark: something below it changed since the last sync.</summary>
    public const char ChildChangedMark = '•';

    /// <summary>Changed since the last sync (or commit, without a server): 'A', 'M', 'D', 'R', <see cref="ChildChangedMark"/>; default when not.</summary>
    [ObservableProperty] public partial char GitMark { get; set; }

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
    /// <summary>A collection's variables, on the Variables tab.</summary>
    [RelayCommand] void EditVariables() => owner.EditVariables(Item.Collection);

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
    [RelayCommand] void Blame() => owner.ShowBlame(Item);
    [RelayCommand] void Monitor() { if (Item is Folder { Parent: null } c) MonitorsViewModel.Open(owner, c); }
    [RelayCommand] Task MockServer() => owner.GetMocks().ShowAsync();
    [RelayCommand] void ExpandAll() => owner.Sidebar.SetExpanded(this, true);
    [RelayCommand] void CollapseAll() => owner.Sidebar.SetExpanded(this, false);
    [RelayCommand] Task CopyName() => Ui.CopyTextAsync(Item.Name);
    [RelayCommand] Task CopyId() => Ui.CopyTextAsync(Item.Id.ToString());
    [RelayCommand] Task CopyUrl() => Item is RequestItem { Url.Length: > 0 } r ? Ui.CopyTextAsync(r.Url) : Task.CompletedTask;

    /// <summary>The saved request (variables resolved) as a curl command.</summary>
    [RelayCommand] Task CopyCurl() => Item is RequestItem r ? Ui.CopyTextAsync(CurlConverter.ToCurl(r, owner.CreateVariableContext(r))) : Task.CompletedTask;

    /// <summary>Opens the request with its response pane on the History section (the newest recorded response shown).</summary>
    [RelayCommand]
    async Task ResponseHistory()
    {
        owner.Open(Item);
        if (owner.SelectedTab is RequestTabViewModel tab && tab.ItemModel == Item) await ResponseViewModel.ShowHistoryAsync(tab);
    }

    /// <summary>"Move to ▸": this collection's folders as nested submenus, "Top level" first. Never this node or anything under it.</summary>
    public IReadOnlyList<MoveTarget> MoveTargets => IsCollection ? [] : Entries(Item.Collection, "Top level");

    /// <summary>"Move to collection ▸": every other collection, each opening onto its top level and folders.</summary>
    public IReadOnlyList<MoveTarget> CollectionTargets =>
        IsCollection ? [] : [.. owner.Workspace.Collections.Where(c => c != Item.Collection).Select(c => Target(c, "Top level"))];

    /// <summary>A leaf folder moves on click; one with sub-folders opens a submenu.</summary>
    MoveTarget Target(Folder f, string hereLabel) =>
        f.Folders.Exists(sub => sub != Item)
            ? new MoveTarget(f.Name, null, () => Entries(f, hereLabel))
            : new MoveTarget(f.Name, MoveCommand(f));

    /// <summary>"Move here" (disabled for the current parent), then the sub-folders.</summary>
    List<MoveTarget> Entries(Folder f, string hereLabel) =>
        [new(hereLabel, MoveCommand(f)), .. f.Folders.Where(sub => sub != Item).Select(sub => Target(sub, "Move here"))];

    RelayCommand MoveCommand(Folder f) => new(() => owner.Drop(Item, f, before: false), () => f != Item.Parent);

    [RelayCommand]
    void Run()
    {
        if (Item is Folder f) CollectionRunnerViewModel.Open(owner, f);
    }

    /// <summary>Opens the Export dialog with this item checked.</summary>
    [RelayCommand] void Export() => ExportViewModel.Open(owner, Item);

    /// <summary>Default environment ▸ (a collection): None or an environment, the current one marked; opening its requests switches to it.</summary>
    public IReadOnlyList<MoveTarget> DefaultEnvironmentTargets
    {
        get
        {
            if (Item is not Folder { Parent: null } collection) return [];
            var current = owner.DefaultEnvironmentOf(collection);
            string Mark(bool on, string label) => (on ? "✓ " : "") + label;
            return
            [
                new MoveTarget(Mark(current is null, "None"), new RelayCommand(() => owner.SetDefaultEnvironment(collection, null))),
                .. owner.Workspace.Environments.Where(e => e.AppliesTo(collection)).Select(e => new MoveTarget(Mark(current?.Id == e.Id, e.Display), new RelayCommand(() => owner.SetDefaultEnvironment(collection, e)))),
            ];
        }
    }

    /// <summary>Send with ▸ (a request): one send with another environment, the active one marked and unchanged.</summary>
    public IReadOnlyList<MoveTarget> SendTargets => Item is not RequestItem { Kind: RequestKind.Http or RequestKind.GraphQL } ? []
        : [.. owner.EnvironmentOptions.Select(e => new MoveTarget((e == owner.SelectedEnvironment ? "✓ " : "") + e.Name, new AsyncRelayCommand(() =>
        {
            owner.Open(Item);
            return (owner.SelectedTab as RequestTabViewModel)?.SendWithEnvironmentCommand.ExecuteAsync(e) ?? Task.CompletedTask;
        })))];

    /// <summary>Copy as ▸: the item (and what is under it) in a format, on the clipboard.</summary>
    public IReadOnlyList<MoveTarget> CopyTargets =>
        [.. Core.Export.Exporter.Formats.Select(f => new MoveTarget(f.Name, new AsyncRelayCommand(() => ExportViewModel.CopyAsAsync(owner, Item, f))))];

    /// <summary>Export as ▸: one entry per format, each exporting this item (and what is under it) in one step.</summary>
    public IReadOnlyList<MoveTarget> ExportTargets =>
        [.. ExportPreset.For(owner, Item.Collection.Id) is { } preset
                ? [new MoveTarget(preset.Label, new AsyncRelayCommand(() => ExportViewModel.ExportAgainAsync(owner, Item.Collection)))]
                : Array.Empty<MoveTarget>(),
            .. Core.Export.Exporter.Formats.Select(f => new MoveTarget(f.Name + "…", new AsyncRelayCommand(() => ExportViewModel.QuickExportAsync(owner, Item, f)))),
            new MoveTarget("PostFree bundle (.zip)…", new AsyncRelayCommand(() => owner.ExportItemBundleAsync(Item)))];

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
