using System.ComponentModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A center tab. Edits live in the tab VM (the model is untouched until Save), and dirtiness is
/// "what Save would write differs from what was last saved", so undoing an edit clears the dot.
/// </summary>
public abstract partial class TabViewModel(WorkspaceViewModel owner) : ObservableObject
{
    string _saved = "";

    public WorkspaceViewModel Owner { get; } = owner;

    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial bool IsDirty { get; set; }

    /// <summary>The tree item this tab edits (null for non-item tabs).</summary>
    public virtual object? Item => null;

    /// <summary>JSON of what <see cref="Save"/> would persist.</summary>
    protected abstract object SnapshotModel();
    protected abstract void SaveCore();

    protected static string ToJson(object model) => JsonSerializer.Serialize(model, model.GetType(), WorkspaceStore.Json);

    /// <summary>Call at the end of the derived constructor, once all fields are loaded.</summary>
    protected void MarkClean()
    {
        _saved = ToJson(SnapshotModel());
        IsDirty = false;
    }

    /// <summary>After a rename on disk: the saved snapshot now carries the new name.</summary>
    public void Retitle(string title)
    {
        Title = title;
        if (!IsDirty) MarkClean();
    }

    protected void Recompute(object? sender = null, EventArgs? e = null)
    {
        if (_saved.Length == 0) return; // still loading
        IsDirty = ToJson(SnapshotModel()) != _saved;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not (nameof(IsDirty) or nameof(Title))) Recompute();
    }

    [RelayCommand]
    public void Save()
    {
        SaveCore();
        MarkClean();
        Owner.OnSaved(Item);
        Owner.Changed($"Update {Title}");
    }

    /// <summary>The tab left the workspace (closed, its item deleted, or the workspace switched): release live sessions.</summary>
    public virtual void OnClosed() { }

    [RelayCommand]
    async Task Close() => await Owner.CloseTabAsync(this);
}
