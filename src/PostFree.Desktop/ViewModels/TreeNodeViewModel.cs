using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;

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
    [ObservableProperty] public partial bool IsEditing { get; set; }
    [ObservableProperty] public partial string EditName { get; set; } = "";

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
