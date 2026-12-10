using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>Side-by-side read-only JSON for <see cref="Ui.Show"/>: the tab's unsaved edits vs. the saved (remote) version.</summary>
public sealed record JsonCompare(string Title, string Mine, string Theirs);

/// <summary>What a sync or teammate did to the item behind a dirty tab.</summary>
public enum RemoteState { None, Changed, Deleted }

/// <summary>
/// A center tab. Edits live in the tab VM (the model is untouched until Save) and are the tab's draft; any edit to a model field
/// sets <see cref="IsDirty"/> (a flag, no re-serializing per keystroke). Remote changes to the item arrive as <see cref="WorkspaceChanged"/>:
/// clean tabs reload in place, dirty ones show a conflict bar (<see cref="Remote"/>).
/// </summary>
public abstract partial class TabViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    bool _loading;

    protected TabViewModel(WorkspaceViewModel owner)
    {
        Owner = owner;
        WeakReferenceMessenger.Default.Register(this);
    }

    public WorkspaceViewModel Owner { get; }

    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial bool IsDirty { get; set; }

    /// <summary>Pinned tabs stay at the left of their pane and survive "close others / to the right / all".</summary>
    // NOTE: not persisted in the session file.
    [ObservableProperty] public partial bool IsPinned { get; set; }

    /// <summary>Selected editor sub-tab (Params/Headers/Body/... for requests); restored with the session.</summary>
    [ObservableProperty] public partial int SubTab { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoteMessage))]
    public partial RemoteState Remote { get; set; }

    public string RemoteMessage => Remote switch
    {
        RemoteState.Changed => "Changed by sync/teammate while you were editing.",
        RemoteState.Deleted => "Deleted remotely. Your edits are still here.",
        _ => "",
    };

    /// <summary>The tree item this tab edits (null for non-item tabs).</summary>
    public virtual object? Item => null;

    /// <summary>
    /// Ctrl+Click on a <c>{{variable}}</c>: open where it's defined (collection variables, globals or environments). Unknown ones
    /// get a new row in the active environment.
    /// </summary>
    public void EditVariable(string name, string? scope)
    {
        if (scope == "Collection" && Item is TreeItem item)
        {
            Owner.Open(item.Collection);
            if (Owner.SelectedTab is FolderTabViewModel folder)
            {
                folder.SubTab = 3; // Variables
                folder.RevealVariable = name;
            }
            return;
        }
        // The environment this tab resolves with: the editor's own selection, else the active one where it applies.
        var env = this is EnvironmentsTabViewModel { Selected: { } selected } ? selected.Model : Item is TreeItem t ? Owner.EnvironmentFor(t) : Owner.ActiveEnvironment;
        Owner.OpenEnvironments();
        if (Owner.SelectedTab is not EnvironmentsTabViewModel envs) return;
        if (scope == "Globals") envs.Section = EnvironmentsTabViewModel.GlobalsSection;
        else
        {
            envs.Edit(envs.Environments.FirstOrDefault(e => e.Model.Id == env?.Id) ?? envs.Selected);
            if (scope is null && envs.Selected is { } target && target.Variables.All(v => v.Key != name))
                target.Variables.Add(new EnvVarViewModel { Key = name });
        }
        envs.RevealVariable = name;
    }

    /// <summary>The item as currently edited (what <see cref="Save"/> would persist).</summary>
    protected abstract object SnapshotModel();
    protected abstract void SaveCore();
    /// <summary>Loads the editor fields from <paramref name="source"/> (the saved item, or a draft of it).</summary>
    protected abstract void Fill(object source);
    protected abstract object ParseDraft(string json);
    /// <summary>Properties that are part of the saved item; setting one marks the tab dirty.</summary>
    protected abstract bool IsModelProperty(string? name);

    /// <summary>Recreates a remotely deleted item and rebinds the tab to it (Save then writes the edits).</summary>
    protected virtual void RecreateItem() { }

    protected void MarkDirty(object? sender = null, EventArgs? e = null)
    {
        if (_loading) return;
        IsDirty = true;
        Owner.SessionChanged();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (IsModelProperty(e.PropertyName)) MarkDirty();
        else if (e.PropertyName == nameof(SubTab)) Owner.SessionChanged();
    }

    /// <summary>Loads fields without marking the tab dirty.</summary>
    protected void LoadFields(object source)
    {
        _loading = true;
        try { Fill(source); }
        finally { _loading = false; }
    }

    /// <summary>Reloads the editor from the saved item, discarding edits.</summary>
    public void Reload()
    {
        if (Item is null) return;
        LoadFields(Item);
        if (Item is TreeItem t) Title = t.Name;
        IsDirty = false;
        Remote = RemoteState.None;
    }

    /// <summary>JSON of the unsaved edits, or null when clean.</summary>
    public string? DraftJson() => IsDirty ? WorkspaceViewModel.ToJson(SnapshotModel()) : null;

    /// <summary>Restores unsaved edits (from the session file); the tab comes back dirty.</summary>
    public void LoadDraft(string json)
    {
        LoadFields(ParseDraft(json));
        IsDirty = true;
    }

    [RelayCommand]
    public void Save()
    {
        if (Remote == RemoteState.Deleted)
        {
            SaveAsNew();
            return;
        }
        SaveCore();
        IsDirty = false;
        Remote = RemoteState.None;
        if (Item is not null) Owner.ItemSaved(Item, Title, this);
    }

    /// <summary>Save from a close prompt (one tab, the window, Save all): done when it returns; false if the tab is still unsaved
    /// (a name dialog was cancelled, a write failed). Tabs whose save asks something first override it.</summary>
    public virtual Task<bool> SaveForCloseAsync()
    {
        Save();
        return Task.FromResult(!IsDirty);
    }

    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace != Owner || ReferenceEquals(m.Origin, this)) return;
        if (Item is null || !ReferenceEquals(m.Item, Item))
        {
            OnOtherChange(m);
            return;
        }
        switch (m.Kind)
        {
            case ChangeKind.Renamed:
                Title = ((TreeItem)Item).Name;
                break;
            case ChangeKind.Updated when IsDirty && m.Remote:
                Remote = RemoteState.Changed;
                break;
            case ChangeKind.Updated:
                Reload(); // clean tab, or a local "replace" such as a history restore
                break;
            case ChangeKind.Deleted when IsDirty && m.Remote:
                Remote = RemoteState.Deleted;
                break;
            case ChangeKind.Deleted:
                Owner.Tabs.Remove(this);
                break;
        }
    }

    /// <summary>Changes to anything other than this tab's item (e.g. environments for the environments tab).</summary>
    protected virtual void OnOtherChange(WorkspaceChanged m) { }

    // ---- Conflict bar ----

    /// <summary>Reload (discard mine).</summary>
    [RelayCommand] void TakeRemote() => Reload();

    /// <summary>Keep mine: the next save overwrites the remote version.</summary>
    [RelayCommand] void KeepMine() => Remote = RemoteState.None;

    [RelayCommand]
    void Compare()
    {
        if (Item is null) return;
        Ui.Show(new JsonCompare($"Compare: {Title}", WorkspaceViewModel.ToJson(SnapshotModel()), WorkspaceViewModel.ToJson(Item)));
    }

    [RelayCommand]
    void SaveAsNew()
    {
        RecreateItem();
        Remote = RemoteState.None;
        Save();
    }

    [RelayCommand]
    void Discard() => Owner.Tabs.Remove(this);

    /// <summary>The tab left the workspace (closed, its item deleted, or the workspace switched): release live sessions.</summary>
    public virtual void OnClosed() => WeakReferenceMessenger.Default.UnregisterAll(this);

    [RelayCommand]
    async Task Close() => await Owner.CloseTabAsync(this);
}
