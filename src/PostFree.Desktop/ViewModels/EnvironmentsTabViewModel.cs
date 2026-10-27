using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Environment manager and globals editor. Create/delete hit disk immediately; names, variables and globals are saved with Ctrl+S.
/// Initial values go to the shared .env.json; current values (and every secret) go to <see cref="WorkspaceViewModel.State"/>.
/// Globals are shared through workspace.json.
/// </summary>
public sealed partial class EnvironmentsTabViewModel : TabViewModel
{
    public EnvironmentsTabViewModel(WorkspaceViewModel owner) : base(owner)
    {
        Title = "Environments";
        LoadFields(Owner.ActiveEnvironment?.Id ?? Guid.Empty);
        Environments.Changed += MarkDirty;
        Globals.Changed += MarkDirty;
    }

    protected override bool IsModelProperty(string? name) => false;

    protected override object ParseDraft(string json) => throw new NotSupportedException();

    protected override void Fill(object source) => Load(source as Guid?);

    public TrackedCollection<EnvironmentViewModel> Environments { get; } = [];
    [ObservableProperty] public partial EnvironmentViewModel? Selected { get; set; }
    public TrackedCollection<KeyValueViewModel> Globals { get; } = [];

    /// <summary>0: environments, 1: globals.</summary>
    [ObservableProperty] public partial int Section { get; set; }

    void Load(Guid? selectId)
    {
        Environments.ReplaceAll(Owner.Workspace.Environments.Select(e => new EnvironmentViewModel(e, Owner.State.CurrentValues(e.Id))));
        Selected = Environments.FirstOrDefault(e => e.Model.Id == selectId) ?? Environments.FirstOrDefault();
        Globals.ReplaceAll(Owner.Workspace.Info.Globals.Select(KeyValueViewModel.From));
    }

    /// <summary>Environments or current values changed outside the editor (script run, import, sync): show them unless the user has pending edits.</summary>
    // NOTE: a dirty environments tab keeps its edits without a conflict bar; saving overwrites the shared files (last writer wins).
    public void ReloadIfClean()
    {
        if (IsDirty) return;
        LoadFields(Selected?.Model.Id ?? Guid.Empty);
        IsDirty = false;
    }

    protected override void OnOtherChange(WorkspaceChanged m)
    {
        if (m.Workspace == Owner && m.Item is EnvironmentModel or WorkspaceInfo or null) ReloadIfClean();
    }

    protected override object SnapshotModel() => new
    {
        Environments = Environments.Select(e => new { e.Model.Id, e.Name, Variables = e.ToModel(), Current = e.CurrentValues() }).ToList(),
        Globals = KeyValues.ToModel(Globals),
    };

    protected override void SaveCore()
    {
        foreach (var env in Environments)
        {
            if (env.Name != env.Model.Name && env.Name.Trim().Length > 0)
            {
                // Rename = new file under the new name, same Id (identity lives inside the file).
                var renamed = Owner.Store.CreateEnvironment(Owner.Workspace, env.Name.Trim());
                renamed.Id = env.Model.Id;
                Owner.Store.Delete(Owner.Workspace, env.Model);
                env.Model = renamed;
            }
            env.NormalizeSecrets();
            env.Model.Variables = env.ToModel();
            Owner.Store.Save(env.Model);
            ClearState(env.Model.Id);
            foreach (var (key, (value, secret)) in env.CurrentValues()) Owner.State.Set(env.Model.Id, key, value, secret);
        }
        Owner.Workspace.Info.Globals = KeyValues.ToModel(Globals);
        Owner.Store.SaveInfo(Owner.Workspace.Info); // unchanged bytes are skipped
        Owner.SaveState();
        Owner.RefreshEnvironments();
        Owner.Changed("Update environments");
    }

    void ClearState(Guid envId)
    {
        foreach (var key in Owner.State.CurrentValues(envId).Keys) Owner.State.Remove(envId, key);
    }

    [RelayCommand]
    void Create()
    {
        var model = Owner.Store.CreateEnvironment(Owner.Workspace, "New Environment");
        var vm = new EnvironmentViewModel(model, new Dictionary<string, string>());
        Environments.Add(vm);
        Selected = vm;
        Owner.RefreshEnvironments();
        Owner.Changed("Add environment");
    }

    [RelayCommand]
    async Task Delete(EnvironmentViewModel? env)
    {
        if (env is null || !await Dialogs.ConfirmAsync("Delete environment", $"Delete \"{env.Name}\"?", "Delete")) return;
        Owner.Store.Delete(Owner.Workspace, env.Model);
        ClearState(env.Model.Id);
        Owner.SaveState();
        Environments.Remove(env);
        Selected = Environments.FirstOrDefault();
        Owner.RefreshEnvironments();
        Owner.Changed($"Delete environment {env.Name}");
    }
}

public sealed partial class EnvironmentViewModel : ObservableObject
{
    /// <param name="currentValues">Local current values (secrets included) from <see cref="PostFree.Core.Http.LocalState"/>.</param>
    public EnvironmentViewModel(EnvironmentModel model, IReadOnlyDictionary<string, string> currentValues)
    {
        Model = model;
        Name = model.Name;
        Variables.ReplaceAll(model.Variables.Select(v => new EnvVarViewModel
        {
            Enabled = v.Enabled,
            Key = v.Key,
            Secret = v.Secret,
            Value = v.Secret ? "" : v.Value,
            Current = currentValues.GetValueOrDefault(v.Key) ?? "",
        }));
        // Keys a script set that the environment doesn't define yet (pm.environment.set) show up as local-only rows.
        foreach (var (key, value) in currentValues.Where(kv => model.Variables.All(v => v.Key != kv.Key)))
            Variables.Add(new EnvVarViewModel { Key = key, Current = value });
        Variables.Changed += (_, _) => OnPropertyChanged(nameof(Variables));
    }

    public EnvironmentModel Model { get; set; }
    [ObservableProperty] public partial string Name { get; set; } = "";
    public TrackedCollection<EnvVarViewModel> Variables { get; } = [];

    /// <summary>What's written to the shared file: initial values, secrets blanked.</summary>
    public List<EnvVariable> ToModel() =>
        [.. Variables.Where(v => v.Key.Length > 0).Select(v => new EnvVariable { Key = v.Key, Enabled = v.Enabled, Secret = v.Secret, Value = v.Secret ? "" : v.Value })];

    /// <summary>What goes to local state: non-empty current values by key.</summary>
    public Dictionary<string, (string Value, bool Secret)> CurrentValues() =>
        Variables.Where(v => v.Key.Length > 0 && v.Current.Length > 0).GroupBy(v => v.Key).ToDictionary(g => g.Key, g => (g.Last().Current, g.Last().Secret));

    /// <summary>A secret's initial value is never shared: one typed there moves to the (local) current value.</summary>
    public void NormalizeSecrets()
    {
        foreach (var v in Variables.Where(v => v.Secret && v.Value.Length > 0))
        {
            if (v.Current.Length == 0) v.Current = v.Value;
            v.Value = "";
        }
    }
}

public sealed partial class EnvVarViewModel : ObservableObject, IKeyValueRow
{
    [ObservableProperty] public partial bool Enabled { get; set; } = true;
    [ObservableProperty] public partial string Key { get; set; } = "";

    /// <summary>Initial value: shared through the workspace files.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayValue))]
    public partial string Value { get; set; } = "";

    /// <summary>Current value: local only; overrides <see cref="Value"/> when set.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayCurrent))]
    public partial string Current { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayValue), nameof(DisplayCurrent))]
    public partial bool Secret { get; set; }

    /// <summary>Masked when <see cref="Secret"/>; the real value shows only while editing the cell.</summary>
    public string DisplayValue => Mask(Value);
    public string DisplayCurrent => Mask(Current);

    string Mask(string value) => Secret && value.Length > 0 ? "••••••••" : value;
}
