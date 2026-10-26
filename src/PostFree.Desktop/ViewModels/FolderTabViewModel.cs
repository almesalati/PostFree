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
        LoadFields(folder);
        Auth.PropertyChanged += MarkDirty;
        Variables.Changed += MarkDirty;
    }

    public override object Item => _folder;
    public Folder ItemModel => _folder;
    public bool IsCollection => _folder.Parent is null;

    [ObservableProperty] public partial string Description { get; set; } = "";
    public AuthViewModel Auth { get; }
    [ObservableProperty] public partial string PreRequestScript { get; set; } = "";
    [ObservableProperty] public partial string TestScript { get; set; } = "";
    public TrackedCollection<KeyValueViewModel> Variables { get; } = [];

    protected override bool IsModelProperty(string? name) => name is nameof(Description) or nameof(PreRequestScript) or nameof(TestScript);

    protected override object ParseDraft(string json) => JsonSerializer.Deserialize<Folder>(json, WorkspaceStore.Json)!;

    protected override void Fill(object source)
    {
        var folder = (Folder)source;
        Description = folder.Description ?? "";
        Auth.Load(folder.Auth);
        PreRequestScript = folder.Scripts.PreRequest ?? "";
        TestScript = folder.Scripts.Test ?? "";
        Variables.ReplaceAll(folder.Variables.Select(KeyValueViewModel.From));
    }

    Folder Build() => new()
    {
        Id = _folder.Id, Name = _folder.Name, Seq = _folder.Seq,
        Description = Description.Length == 0 ? null : Description,
        Auth = Auth.ToModel(),
        Scripts = new ScriptSet
        {
            PreRequest = PreRequestScript.Length == 0 ? null : PreRequestScript,
            Test = TestScript.Length == 0 ? null : TestScript,
        },
        Variables = KeyValues.ToModel(Variables),
    };

    protected override object SnapshotModel() => Build();

    protected override void RecreateItem()
    {
        _folder = Owner.Recreate(_folder);
        OnPropertyChanged(nameof(IsCollection));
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
