using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Environment manager. Create/delete hit disk immediately; names and variables are saved with Ctrl+S.
/// Secret values never go into the shared .env.json: they're kept in <see cref="WorkspaceViewModel.CurrentValues"/>.
/// </summary>
public sealed partial class EnvironmentsTabViewModel : TabViewModel
{
    public EnvironmentsTabViewModel(WorkspaceViewModel owner) : base(owner)
    {
        Title = "Environments";
        Environments.ReplaceAll(owner.Workspace.Environments.Select(e => new EnvironmentViewModel(e, owner.CurrentValues.GetValueOrDefault(e.Id))));
        Selected = Owner.ActiveEnvironment is { } active ? Environments.FirstOrDefault(e => e.Model == active) : Environments.FirstOrDefault();
        Environments.Changed += Recompute;
        MarkClean();
    }

    public TrackedCollection<EnvironmentViewModel> Environments { get; } = [];
    [ObservableProperty] public partial EnvironmentViewModel? Selected { get; set; }

    protected override object SnapshotModel() =>
        Environments.Select(e => new { e.Model.Id, e.Name, Variables = e.ToModel(), Secrets = e.SecretValues() }).ToList();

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
            env.Model.Variables = env.ToModel();
            Owner.Store.Save(env.Model);
            Owner.CurrentValues[env.Model.Id] = env.SecretValues();
        }
        Owner.RefreshEnvironments();
    }

    [RelayCommand]
    void Create()
    {
        var model = Owner.Store.CreateEnvironment(Owner.Workspace, "New Environment");
        var vm = new EnvironmentViewModel(model, null);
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
        Owner.CurrentValues.Remove(env.Model.Id);
        Environments.Remove(env);
        Selected = Environments.FirstOrDefault();
        Owner.RefreshEnvironments();
        Owner.Changed($"Delete environment {env.Name}");
    }
}

public sealed partial class EnvironmentViewModel : ObservableObject
{
    public EnvironmentViewModel(EnvironmentModel model, Dictionary<string, string>? currentValues)
    {
        Model = model;
        Name = model.Name;
        Variables.ReplaceAll(model.Variables.Select(v => new EnvVarViewModel
        {
            Enabled = v.Enabled,
            Key = v.Key,
            Secret = v.Secret,
            Value = v.Secret ? currentValues?.GetValueOrDefault(v.Key) ?? "" : v.Value,
        }));
        Variables.Changed += (_, _) => OnPropertyChanged(nameof(Variables));
    }

    public EnvironmentModel Model { get; set; }
    [ObservableProperty] public partial string Name { get; set; } = "";
    public TrackedCollection<EnvVarViewModel> Variables { get; } = [];

    /// <summary>What's written to the shared file: secret values blanked.</summary>
    public List<EnvVariable> ToModel() =>
        [.. Variables.Where(v => v.Key.Length > 0).Select(v => new EnvVariable { Key = v.Key, Enabled = v.Enabled, Secret = v.Secret, Value = v.Secret ? "" : v.Value })];

    public Dictionary<string, string> SecretValues() =>
        Variables.Where(v => v.Secret && v.Key.Length > 0).GroupBy(v => v.Key).ToDictionary(g => g.Key, g => g.Last().Value);
}

public sealed partial class EnvVarViewModel : ObservableObject
{
    [ObservableProperty] public partial bool Enabled { get; set; } = true;
    [ObservableProperty] public partial string Key { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayValue))]
    public partial string Value { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayValue))]
    public partial bool Secret { get; set; }

    /// <summary>Masked when <see cref="Secret"/>; the real value shows only while editing the cell.</summary>
    public string DisplayValue => Secret && Value.Length > 0 ? "••••••••" : Value;
}
