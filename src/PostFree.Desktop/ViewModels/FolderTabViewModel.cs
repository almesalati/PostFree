using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>Collection / folder settings: description, auth, scripts and (collections only) variables.</summary>
public sealed partial class FolderTabViewModel : TabViewModel
{
    Folder _folder;

    public FolderTabViewModel(WorkspaceViewModel owner, Folder folder) : base(owner)
    {
        _folder = folder;
        Title = folder.Name;
        Auth = new AuthViewModel(folder, owner);
        Scripts = new ScriptsViewModel(owner);
        LoadFields(folder);
        EditDescription = Description.Length == 0; // nothing to read yet: start in the editor
        Auth.PropertyChanged += MarkDirty;
        Scripts.Changed += MarkDirty;
        Variables.Changed += MarkDirty;
    }

    public override object Item => _folder;
    public Folder ItemModel => _folder;
    public bool IsCollection => _folder.Parent is null;
    /// <summary>Its sidebar node, whose commands the page's menu (the sidebar's collection / folder menu) runs.</summary>
    public TreeNodeViewModel? Node => Owner.FindNode(_folder);

    [ObservableProperty] public partial string Description { get; set; } = "";

    /// <summary>Overview: the Markdown source in an editor (true) or rendered (false).</summary>
    [ObservableProperty] public partial bool EditDescription { get; set; }

    /// <summary>The Markdown the rendered overview shows: follows <see cref="Description"/> only while it's shown, so typing renders nothing.</summary>
    [ObservableProperty] public partial string PreviewDescription { get; private set; } = "";

    partial void OnDescriptionChanged(string value)
    {
        if (!EditDescription) PreviewDescription = value;
    }

    partial void OnEditDescriptionChanged(bool value)
    {
        if (!value) PreviewDescription = Description;
    }
    public AuthViewModel Auth { get; }
    /// <summary>This folder's own steps; its parents' steps are shown as inherited.</summary>
    public ScriptsViewModel Scripts { get; }
    public TrackedCollection<KeyValueViewModel> Variables { get; } = [];

    /// <summary>A variable for the Variables page to scroll to and focus (Ctrl+Click on it); the page resets it to null.</summary>
    [ObservableProperty] public partial string? RevealVariable { get; set; }

    protected override bool IsModelProperty(string? name) => name is nameof(Description);

    protected override object ParseDraft(string json) => JsonSerializer.Deserialize<Folder>(json, WorkspaceStore.Json)!;

    protected override void Fill(object source)
    {
        var folder = (Folder)source;
        Description = folder.Description ?? "";
        Auth.Load(folder.Auth);
        Scripts.Load(_folder, folder.Scripts);
        Variables.ReplaceAll(folder.Variables.Select(KeyValueViewModel.From));
    }

    Folder Build() => new()
    {
        Id = _folder.Id, Name = _folder.Name, Seq = _folder.Seq,
        Description = Description.Length == 0 ? null : Description,
        Auth = Auth.ToModel(),
        Scripts = Scripts.ToModel(),
        Variables = KeyValues.ToModel(Variables),
    };

    protected override object SnapshotModel() => Build();

    protected override void RecreateItem()
    {
        _folder = Owner.Recreate(_folder);
        OnPropertyChanged(nameof(IsCollection));
    }

    protected override void OnOtherChange(WorkspaceChanged m)
    {
        if (m.Item is Folder || m.Kind == ChangeKind.Reloaded) Scripts.RefreshInherited(_folder);
    }

    /// <summary>The Variables tab saved this collection's variables: an edited page takes them unless its own were edited too.</summary>
    // NOTE: variables edited in both places at once: the last save wins.
    internal void VariablesSaved(List<KeyValue> before)
    {
        if (IsDirty && PlainVariablesViewModel.Same(KeyValues.ToModel(Variables), before)) Variables.ReplaceAll(_folder.Variables.Select(KeyValueViewModel.From));
    }

    protected override void SaveCore()
    {
        var f = Build();
        _folder.Description = f.Description;
        _folder.Auth = f.Auth;
        _folder.Scripts = f.Scripts;
        _folder.Variables = f.Variables;
        Owner.Store.Save(_folder);
    }
}
