using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>Sidebar node for a collection, folder or request. Commands delegate to the owning workspace.</summary>
public sealed partial class TreeNodeViewModel(TreeItem item, WorkspaceViewModel owner) : ObservableObject
{
    public TreeItem Item { get; } = item;
    public ObservableCollection<TreeNodeViewModel> Children { get; } = [];

    public bool IsFolder => Item is Folder;
    public bool IsCollection => Item is Folder { Parent: null };

    public string Badge => Item is RequestItem r
        ? r.Kind switch
        {
            RequestKind.WebSocket => "WS",
            RequestKind.GraphQL => "GQL",
            RequestKind.Grpc => "gRPC",
            _ => r.Method.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ? "DEL" : r.Method.ToUpperInvariant(),
        }
        : "";

    [ObservableProperty] public partial string Name { get; set; } = item.Name;
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool IsVisible { get; set; } = true;

    /// <summary>
    /// What the tree shows: <see cref="Children"/>, or the matching subset while searching. Filtering swaps lists instead of
    /// collapsing containers, which would make the virtualizing panel realize every hidden row.
    /// </summary>
    public IList<TreeNodeViewModel> Items
    {
        get => field ?? Children;
        set => SetProperty(ref field, value);
    }
    [ObservableProperty] public partial bool IsEditing { get; set; }
    [ObservableProperty] public partial string EditName { get; set; } = "";

    partial void OnIsExpandedChanged(bool value) => owner.SessionChanged();
    partial void OnIsSelectedChanged(bool value) => owner.SessionChanged();

    /// <summary>Where "new folder/request" goes when invoked on this node.</summary>
    Folder TargetFolder => Item as Folder ?? Item.Parent!;

    public void Refresh()
    {
        Name = Item.Name;
        OnPropertyChanged(nameof(Badge));
    }

    [RelayCommand] void Open() => owner.Open(Item);
    [RelayCommand] void NewFolder() => owner.NewFolder(TargetFolder);
    [RelayCommand] void NewRequest(RequestKind kind) => owner.NewRequest(TargetFolder, kind);
    [RelayCommand] void Duplicate() => owner.Duplicate(Item);
    [RelayCommand] async Task Delete() => await owner.DeleteAsync(Item);
    [RelayCommand] void History() => owner.ShowHistory(Item);
    [RelayCommand] void Monitor() { if (Item is Folder { Parent: null } c) MonitorsWindow.Open(owner, c); }

    [RelayCommand]
    void Run()
    {
        if (Item is Folder f) CollectionRunnerWindow.Open(owner, f);
    }

    /// <summary>Saves the collection / folder (as saved on disk) as Postman v2.1 JSON.</summary>
    [RelayCommand]
    async Task Export()
    {
        if (Item is not Folder f) return;
        var dlg = new SaveFileDialog
        {
            Title = "Export as Postman collection",
            FileName = $"{f.Name}.postman_collection.json",
            Filter = "Postman collection (*.json)|*.json",
        };
        if (dlg.ShowDialog() != true) return;
        try { await File.WriteAllTextAsync(dlg.FileName, await Task.Run(() => PostmanConverter.ExportCollection(f))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.ErrorAsync($"Could not export: {ex.Message}");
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

    /// <summary>Sets visibility from the search text; returns true if this node or a descendant matches.</summary>
    public bool ApplyFilter(string text)
    {
        // A matching folder shows all its children; otherwise only matching descendants.
        var self = text.Length == 0 || Name.Contains(text, StringComparison.OrdinalIgnoreCase);
        var any = false;
        foreach (var c in Children) any |= c.ApplyFilter(self ? "" : text);
        IsVisible = self || any;
        if (text.Length > 0 && !self && any) IsExpanded = true;
        return IsVisible;
    }

    public IEnumerable<TreeNodeViewModel> SelfAndDescendants() => Children.SelectMany(c => c.SelfAndDescendants()).Prepend(this);
}
