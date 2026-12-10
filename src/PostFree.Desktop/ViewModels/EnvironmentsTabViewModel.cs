using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Environment home (every environment at a glance), manager and globals editor. Create/delete hit disk immediately; names,
/// collection locks, variables and globals are saved with Ctrl+S.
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
        Environments.CollectionChanged += (_, _) => RefreshHome();
        Globals.Changed += MarkDirty;
        Owner.PropertyChanged += OnOwnerChanged;
        RefreshHome();
    }

    void OnOwnerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedEnvironment)) RefreshHome();
    }

    public override void OnClosed()
    {
        Owner.PropertyChanged -= OnOwnerChanged;
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;

    protected override object ParseDraft(string json) => throw new NotSupportedException();

    protected override void Fill(object source) => Load(source as Guid?);

    public TrackedCollection<EnvironmentViewModel> Environments { get; } = [];
    [ObservableProperty] public partial EnvironmentViewModel? Selected { get; set; }
    public TrackedCollection<KeyValueViewModel> Globals { get; } = [];

    public const int OverviewSection = 0, EnvironmentsSection = 1, GlobalsSection = 2;

    /// <summary><see cref="OverviewSection"/>, <see cref="EnvironmentsSection"/> or <see cref="GlobalsSection"/>.</summary>
    [ObservableProperty] public partial int Section { get; set; }

    /// <summary>A variable row to scroll to and focus (Ctrl+Click on a <c>{{variable}}</c>); the grid clears it.</summary>
    [ObservableProperty] public partial string? RevealVariable { get; set; }

    /// <summary>The overview's rows: every environment, by collection, folder then name, the active one marked.</summary>
    public RowList<EnvironmentHomeRow> Home { get; } = [];

    /// <summary>"5 environments · 2 locked to a collection".</summary>
    [ObservableProperty] public partial string HomeSummary { get; private set; } = "";

    /// <summary>What an environment can be locked to: every collection, or one of them.</summary>
    public List<CollectionChoice> CollectionChoices { get; private set; } = [];

    void RefreshHome()
    {
        var active = Owner.ActiveEnvironment?.Id;
        // By collection (each collection's own together, those for every collection last), then folder and name.
        Home.ReplaceAll([.. Environments.OrderBy(e => e.Collection.Id is null).ThenBy(e => e.Collection.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => e.Model.Folder, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(e => new EnvironmentHomeRow(e, e.Model.Id == active))]);
        var locked = Environments.Count(e => e.Collection.Id is not null);
        HomeSummary = $"{Environments.Count} environment{(Environments.Count == 1 ? "" : "s")}" + (locked > 0 ? $" · {locked} locked to a collection" : "");
    }

    CollectionChoice Choice(Guid? id) => id is null ? CollectionChoice.All
        : CollectionChoices.FirstOrDefault(c => c.Id == id) ?? new CollectionChoice(id, "Missing collection");

    void Load(Guid? selectId)
    {
        CollectionChoices = [CollectionChoice.All, .. Owner.Workspace.Collections.Select(c => new CollectionChoice(c.Id, c.Name))];
        OnPropertyChanged(nameof(CollectionChoices));
        Environments.ReplaceAll(Owner.Workspace.Environments.Select(e => new EnvironmentViewModel(e, Owner.State.CurrentValues(e.Id)) { Collection = Choice(e.CollectionId) }));
        Selected = Environments.FirstOrDefault(e => e.Model.Id == selectId) ?? Environments.FirstOrDefault();
        Globals.ReplaceAll(Owner.Workspace.Info.Globals.Select(KeyValueViewModel.From));
    }

    /// <summary>Environments or current values changed outside the editor (script run, import, sync): show them unless the user has pending edits.</summary>
    // NOTE: a dirty tab merges local changes into its untouched rows (OnOtherChange) but has no conflict bar: a remote change to
    // a row the user edited is overwritten on save (last writer wins). A per-row conflict marker is the upgrade.
    public void ReloadIfClean()
    {
        if (IsDirty) return;
        LoadFields(Selected?.Model.Id ?? Guid.Empty);
        IsDirty = false;
    }

    protected override void OnOtherChange(WorkspaceChanged m)
    {
        if (m.Workspace != Owner || m.Item is not (EnvironmentModel or WorkspaceInfo or null)) return;
        // With edits pending, a script run (or another local change) still reaches the rows the user hasn't touched, so a later
        // Save doesn't write the stale values back over it.
        if (IsDirty && m.Item is EnvironmentModel model && Environments.FirstOrDefault(e => e.Model.Id == model.Id) is { } env)
            env.Merge(model, Owner.State.CurrentValues(model.Id));
        else ReloadIfClean();
    }

    protected override object SnapshotModel() => new
    {
        Environments = Environments.Select(e => new { e.Model.Id, e.Name, Collection = e.Collection.Id, Variables = e.ToModel(), Current = e.CurrentValues() }).ToList(),
        Globals = KeyValues.ToModel(Globals),
    };

    protected override void SaveCore()
    {
        foreach (var env in Environments)
        {
            if (env.Name != env.Model.Name && env.Name.Trim().Length > 0)
            {
                // Rename = new file under the new name, same Id (identity lives inside the file).
                var renamed = Owner.Store.CreateEnvironment(Owner.Workspace, env.Name.Trim(), env.Model.Folder);
                renamed.Id = env.Model.Id;
                Owner.Store.Delete(Owner.Workspace, env.Model);
                env.Model = renamed;
            }
            env.NormalizeSecrets();
            env.Model.Variables = env.ToModel();
            env.Model.CollectionId = env.Collection.Id;
            Owner.Store.Save(env.Model);
            ClearState(env.Model.Id);
            foreach (var (key, (value, secret)) in env.CurrentValues()) Owner.State.Set(env.Model.Id, key, value, secret);
            env.Rebase();
        }
        Owner.Workspace.Info.Globals = KeyValues.ToModel(Globals);
        Owner.Store.SaveInfo(Owner.Workspace.Info); // unchanged bytes are skipped
        Owner.SaveState();
        Owner.RefreshEnvironments();
        Owner.Changed("Update environments");
        RefreshHome();
    }

    void ClearState(Guid envId)
    {
        foreach (var key in Owner.State.CurrentValues(envId).Keys) Owner.State.Remove(envId, key);
    }

    [RelayCommand]
    void Create()
    {
        var model = Owner.Store.CreateEnvironment(Owner.Workspace, "New Environment");
        if (Owner.ScopeCollection is { } collection) // each collection gets its own; the lock box changes it
        {
            model.CollectionId = collection.Id;
            Owner.Store.Save(model);
        }
        var vm = new EnvironmentViewModel(model, new Dictionary<string, string>()) { Collection = Choice(model.CollectionId) };
        Environments.Add(vm);
        Selected = vm;
        Section = EnvironmentsSection;
        Owner.RefreshEnvironments();
        Owner.Changed("Add environment");
    }

    [RelayCommand]
    async Task Delete(EnvironmentViewModel? env)
    {
        if (env is null || !await Ui.ConfirmAsync("Delete environment", $"Delete \"{env.Name}\"?", "Delete", danger: true)) return;
        Owner.Store.Delete(Owner.Workspace, env.Model);
        ClearState(env.Model.Id);
        Owner.SaveState();
        Environments.Remove(env);
        Selected = Environments.FirstOrDefault();
        Owner.RefreshEnvironments();
        Owner.Changed($"Delete environment {env.Name}");
    }

    /// <summary>Overview: open the environment in the editor.</summary>
    [RelayCommand]
    public void Edit(EnvironmentViewModel? env)
    {
        if (env is not null) Selected = env;
        Section = EnvironmentsSection;
    }

    /// <summary>Overview: make it the active environment (or none, when it already is).</summary>
    [RelayCommand]
    void Use(EnvironmentViewModel? env)
    {
        if (env is not null) Owner.SetActiveEnvironment(Owner.ActiveEnvironment?.Id == env.Model.Id ? null : env.Model);
    }

    /// <summary>A copy of the environment as the tab shows it (unsaved edits included), written at once like <see cref="Create"/>.</summary>
    [RelayCommand]
    public void Duplicate(EnvironmentViewModel? source)
    {
        if (source is null) return;
        source.NormalizeSecrets(); // a secret typed as an initial value is kept as the copy's current value, as a save would
        var model = Owner.Store.CreateEnvironment(Owner.Workspace, source.Name.Trim() + " Copy", source.Model.Folder);
        (model.Variables, model.CollectionId) = (source.ToModel(), source.Collection.Id);
        Owner.Store.Save(model);
        foreach (var (key, (value, secret)) in source.CurrentValues()) Owner.State.Set(model.Id, key, value, secret);
        Owner.SaveState();
        var vm = new EnvironmentViewModel(model, Owner.State.CurrentValues(model.Id)) { Collection = source.Collection };
        Environments.Add(vm);
        Selected = vm;
        Owner.RefreshEnvironments();
        Owner.Changed($"Duplicate environment {source.Name}");
    }
}

/// <summary>
/// An environment's menu on the Environments tab (overview and list). It acts on the tab's copy: the collection lock is an edit
/// saved with Ctrl+S, like the lock box; duplicate and delete hit disk at once, like New.
/// </summary>
public sealed partial class EnvironmentActions(EnvironmentsTabViewModel tab, EnvironmentViewModel env)
{
    WorkspaceViewModel Ws => tab.Owner;
    public string UseHeader => Ws.ActiveEnvironment?.Id == env.Model.Id ? "Stop using" : "Set active";
    public string PinHeader => Ws.Pins.IsPinned(Pins.Environment(env.Model.Id)) ? "Unpin" : "Pin to top";

    /// <summary>Lock to collection ▸: All collections or one of them, the current choice marked.</summary>
    public IReadOnlyList<MoveTarget> LockTargets =>
        [.. tab.CollectionChoices.Select(c => new MoveTarget((c == env.Collection ? "✓ " : "") + c.Name, new RelayCommand(() => env.Collection = c)))];

    [RelayCommand] void Use() => tab.UseCommand.Execute(env);
    [RelayCommand] void Edit() => tab.Edit(env);
    [RelayCommand] void Duplicate() => tab.Duplicate(env);
    [RelayCommand] void TogglePin() => Ws.Pins.Toggle(Pins.Environment(env.Model.Id));
    [RelayCommand] void Compare() => EnvironmentCompareViewModel.Open(Ws, env.Model);
    [RelayCommand] Task Delete() => tab.DeleteCommand.ExecuteAsync(env);
}

/// <summary>What an environment is locked to (<see cref="EnvironmentModel.CollectionId"/>); <see cref="All"/>: not locked.</summary>
public sealed record CollectionChoice(Guid? Id, string Name)
{
    public static readonly CollectionChoice All = new(null, "All collections");
    public override string ToString() => Name;
}

/// <summary>One environment on the overview: a row rebuilt when the list or the active environment changes, not on each edit.</summary>
public sealed class EnvironmentHomeRow(EnvironmentViewModel env, bool isActive)
{
    public EnvironmentViewModel Env { get; } = env;
    public bool IsActive { get; } = isActive;
    public string UseLabel => IsActive ? "Stop using" : "Use";
}

public sealed partial class EnvironmentViewModel : ObservableObject
{
    /// <param name="currentValues">Local current values (secrets included) from <see cref="PostFree.Core.Http.LocalState"/>.</param>
    public EnvironmentViewModel(EnvironmentModel model, IReadOnlyDictionary<string, string> currentValues)
    {
        Model = model;
        Name = model.Name;
        Variables.ReplaceAll(model.Variables.Select(v => Row(v, currentValues.GetValueOrDefault(v.Key))));
        // Keys a script set that the environment doesn't define yet (pf.environment.set) show up as local-only rows.
        foreach (var (key, value) in currentValues.Where(kv => model.Variables.All(v => v.Key != kv.Key)))
            Variables.Add(Row(null, value, key));
        _loadedKeys = [.. Variables.Select(v => v.Key)];
        Variables.Changed += (_, _) => OnPropertyChanged(nameof(Variables));
    }

    readonly HashSet<string> _loadedKeys;

    static EnvVarViewModel Row(EnvVariable? v, string? current, string? key = null)
    {
        var value = v is null || v.Secret ? "" : v.Value;
        return new EnvVarViewModel
        {
            Enabled = v?.Enabled ?? true, Key = v?.Key ?? key!, Secret = v?.Secret ?? false,
            Value = value, LoadedValue = value, Current = current ?? "", LoadedCurrent = current ?? "",
        };
    }

    /// <summary>After a save: what the rows hold now is the saved state <see cref="Merge"/> compares against.</summary>
    public void Rebase()
    {
        foreach (var row in Variables) (row.LoadedValue, row.LoadedCurrent) = (row.Value, row.Current);
        _loadedKeys.Clear();
        _loadedKeys.UnionWith(Variables.Select(v => v.Key));
    }

    /// <summary>
    /// Brings the rows the user hasn't edited up to date with <paramref name="model"/> and its <paramref name="current"/> values,
    /// and adds rows for keys that appeared since loading. Rows with edits keep them; deleted rows stay deleted.
    /// </summary>
    public void Merge(EnvironmentModel model, IReadOnlyDictionary<string, string> current)
    {
        foreach (var row in Variables)
        {
            if (row.Current == row.LoadedCurrent) row.Current = row.LoadedCurrent = current.GetValueOrDefault(row.Key) ?? "";
            if (!row.Secret && row.Value == row.LoadedValue && model.Variables.FirstOrDefault(v => v.Key == row.Key) is { Secret: false } saved)
                row.Value = row.LoadedValue = saved.Value;
        }
        foreach (var v in model.Variables.Where(v => _loadedKeys.Add(v.Key))) Variables.Add(Row(v, current.GetValueOrDefault(v.Key)));
        foreach (var (key, value) in current.Where(kv => _loadedKeys.Add(kv.Key))) Variables.Add(Row(null, value, key));
    }

    public EnvironmentModel Model { get; set; }
    [ObservableProperty] public partial string Name { get; set; } = "";

    /// <summary>The collection it's locked to, or <see cref="CollectionChoice.All"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocked))]
    public partial CollectionChoice Collection { get; set; } = CollectionChoice.All;

    public bool IsLocked => Collection.Id is not null;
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
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LooksSecret))] public partial string Key { get; set; } = "";

    /// <summary>Initial value: shared through the workspace files.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayValue), nameof(LooksSecret))]
    public partial string Value { get; set; } = "";

    /// <summary>Not a secret, but named like one (password, token, key…) with an initial value: that value goes to the shared file
    /// and git. The lock toggle shows a warning.</summary>
    public bool LooksSecret => !Secret && Value.Length > 0 && Core.Assistant.AssistantPrompts.IsSecretName(Key);

    /// <summary>Current value: local only; overrides <see cref="Value"/> when set.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayCurrent))]
    public partial string Current { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayValue), nameof(DisplayCurrent), nameof(LooksSecret))]
    public partial bool Secret { get; set; }

    /// <summary>Masked when <see cref="Secret"/>; the real value shows only while editing the cell.</summary>
    /// <summary>Values as loaded (or last merged): a row still holding them has no edit, so <see cref="EnvironmentViewModel.Merge"/> may refresh it.</summary>
    internal string LoadedValue { get; set; } = "";
    internal string LoadedCurrent { get; set; } = "";

    public string DisplayValue => Mask(Value);
    public string DisplayCurrent => Mask(Current);

    string Mask(string value) => Secret && value.Length > 0 ? "••••••••" : value;
}
