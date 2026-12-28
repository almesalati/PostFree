using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The Variables tab: the globals, the environments and the collections' variables in one searchable list (<see cref="Nav"/>), and the
/// picked one (<see cref="Current"/>) in the editor. The list is scoped to the sidebar's collection unless it shows all
/// (<see cref="SidebarViewModel.ShowAllEnvironments"/>). Create, duplicate and delete hit disk immediately; names, collection locks
/// and variables are saved with Ctrl+S, which writes only the sets that were edited (<see cref="VariableSetViewModel.IsDirty"/>).
/// Initial values go to the shared .env.json; current values (and every secret) go to <see cref="WorkspaceViewModel.State"/>.
/// Globals are shared through workspace.json, a collection's variables through its own file.
/// </summary>
public sealed partial class EnvironmentsTabViewModel : TabViewModel
{
    public EnvironmentsTabViewModel(WorkspaceViewModel owner) : base(owner)
    {
        Title = "Variables";
        LoadFields(Owner);
        Current = FirstInScope();
        Environments.Changed += OnEdited;
        Collections.Changed += OnEdited;
        GlobalSet.Variables.Changed += OnEdited;
        Owner.PropertyChanged += OnOwnerChanged;
        Owner.Sidebar.PropertyChanged += OnSidebarChanged;
    }

    /// <summary>The collection the list is scoped to; null: every set shows.</summary>
    Folder? Scope => Owner.Sidebar.EnvironmentFilter;

    static bool InScope(VariableSetViewModel set, Folder? scope) => scope is null || set switch
    {
        EnvironmentViewModel env => env.Model.AppliesTo(scope),
        PlainVariablesViewModel { Collection: { } collection } => collection.Id == scope.Id,
        _ => true,
    };

    /// <summary>What the editor starts on: the active environment, else the list's first one, else the globals.</summary>
    VariableSetViewModel FirstInScope()
    {
        var scope = Scope;
        return Environments.FirstOrDefault(e => e.IsActive && InScope(e, scope)) ?? Environments.FirstOrDefault(e => InScope(e, scope)) ?? (VariableSetViewModel)GlobalSet;
    }

    /// <summary>Another collection (or show all): the list follows, and the editor leaves a set that isn't in it, unless it has edits.</summary>
    void OnSidebarChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SidebarViewModel.EnvironmentFilter)) return;
        if (Current is { IsDirty: false } current && !InScope(current, Scope)) Current = FirstInScope();
        RefreshNav();
    }

    /// <summary>A set opened from elsewhere (a {{variable}}, the command palette) shows in the list even when it's out of scope.</summary>
    partial void OnCurrentChanged(VariableSetViewModel? value)
    {
        if (value is not null && Query.Length == 0 && !Nav.Contains(value)) RefreshNav();
    }

    void OnOwnerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedEnvironment)) MarkActive();
    }

    void MarkActive()
    {
        var active = Owner.ActiveEnvironment?.Id;
        foreach (var env in Environments) env.IsActive = env.Model.Id == active;
    }

    void OnEdited(object? sender, EventArgs e)
    {
        MarkDirty();
        Edited?.Invoke();
    }

    /// <summary>A variable of any set changed (the {{variable}} highlights follow).</summary>
    public event Action? Edited;

    public override void OnClosed()
    {
        Owner.PropertyChanged -= OnOwnerChanged;
        Owner.Sidebar.PropertyChanged -= OnSidebarChanged;
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;

    protected override object ParseDraft(string json) => throw new NotSupportedException();

    protected override void Fill(object source) => Sync();

    public TrackedCollection<EnvironmentViewModel> Environments { get; } = [];
    public TrackedCollection<PlainVariablesViewModel> Collections { get; } = [];
    public PlainVariablesViewModel GlobalSet { get; } = new(null);
    public TrackedCollection<KeyValueViewModel> Globals => GlobalSet.Variables;

    IEnumerable<VariableSetViewModel> Sets => Environments.Concat<VariableSetViewModel>(Collections).Append(GlobalSet);

    /// <summary>The set in the editor.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Selected), nameof(NavSelected))]
    public partial VariableSetViewModel? Current { get; set; }

    /// <summary>The environment in the editor; null while it shows the globals or a collection.</summary>
    public EnvironmentViewModel? Selected
    {
        get => Current as EnvironmentViewModel;
        set => Current = value;
    }

    /// <summary>A variable row to scroll to and focus (Ctrl+Click on a <c>{{variable}}</c>); the grid clears it.</summary>
    [ObservableProperty] public partial string? RevealVariable { get; set; }

    /// <summary>Set after a create: the view focuses the name box with its text selected, then clears it.</summary>
    [ObservableProperty] public partial bool EditName { get; set; }

    /// <summary>What an environment can be locked to: every collection, or one of them.</summary>
    public List<CollectionChoice> CollectionChoices { get; private set; } = [CollectionChoice.All];

    // ---- The list ----

    /// <summary>The list's rows: <see cref="VariableSetViewModel"/>s under <see cref="VariableGroup"/> captions.</summary>
    public RowList<object> Nav { get; } = [];

    /// <summary>Finds sets by name, collection, folder or the name of a variable in them.</summary>
    [ObservableProperty] public partial string Query { get; set; } = "";
    partial void OnQueryChanged(string value) => RefreshNav();

    [ObservableProperty] public partial bool NothingFound { get; private set; }
    public string NothingFoundText => Scope is { } scope ? $"Nothing matches for {scope.Name}." : "Nothing matches.";

    /// <summary>The list's selection. It ignores the null the list pushes while its rows are replaced, and captions.</summary>
    public object? NavSelected
    {
        get => Current;
        set { if (value is VariableSetViewModel set) Current = set; }
    }

    void RefreshNav()
    {
        var q = Query.Trim();
        var scope = Scope;
        // Unsaved edits never go out of sight, nor does the set in the editor.
        bool Shown(VariableSetViewModel s) => (s.IsDirty || s == Current || InScope(s, scope)) && Matches(s);
        bool Matches(VariableSetViewModel s) => q.Length == 0 || s.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || s.Caption.Contains(q, StringComparison.OrdinalIgnoreCase) || s.Keys.Any(k => k.Contains(q, StringComparison.OrdinalIgnoreCase));
        List<object> rows = [];
        if (Shown(GlobalSet)) rows.Add(GlobalSet);
        // By collection (each collection's own together, those for every collection last), then folder and name.
        List<EnvironmentViewModel> envs = [.. Environments.Where(Shown).OrderBy(e => e.Collection.Id is null)
            .ThenBy(e => e.Collection.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => e.Model.Folder, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)];
        if (envs.Count > 0) rows.AddRange([new VariableGroup("ENVIRONMENTS"), .. envs]);
        List<PlainVariablesViewModel> collections = [.. Collections.Where(Shown)];
        if (collections.Count > 0) rows.AddRange([new VariableGroup("COLLECTIONS"), .. collections]);
        NothingFound = rows.Count == 0;
        OnPropertyChanged(nameof(NothingFoundText));
        if (rows.SequenceEqual(Nav)) return;
        Nav.ReplaceAll(rows);
        OnPropertyChanged(nameof(NavSelected));
    }

    // ---- Loading ----

    CollectionChoice Choice(Guid? id) => id is null ? CollectionChoice.All
        : CollectionChoices.FirstOrDefault(c => c.Id == id) ?? new CollectionChoice(id, "Missing collection");

    /// <summary>
    /// Brings every set up to date with the workspace, in place (the selection, scroll position and focus stay): an unedited one takes
    /// the saved state, an edited one only the rows the user hasn't touched, so a later save doesn't write stale values back. A row
    /// edited here and changed elsewhere keeps the edit and is marked (<see cref="IKeyValueRow.Theirs"/>).
    /// </summary>
    // NOTE: values only: a name, lock, enabled or secret change made elsewhere to something also edited here is overwritten on save.
    void Sync()
    {
        var ws = Owner.Workspace;
        List<CollectionChoice> choices = [CollectionChoice.All, .. ws.Collections.Select(c => new CollectionChoice(c.Id, c.Name))];
        if (!choices.SequenceEqual(CollectionChoices))
        {
            CollectionChoices = choices;
            OnPropertyChanged(nameof(CollectionChoices));
        }
        GlobalSet.Load(null, ws.Info.Globals);

        var collections = Collections.ToDictionary(c => c.Collection!.Id);
        foreach (var model in ws.Collections)
        {
            if (!collections.Remove(model.Id, out var set)) Collections.Add(set = new(model));
            set.Load(model, model.Variables);
        }
        foreach (var gone in collections.Values) Remove(Collections, gone); // nowhere left to save its edits

        var environments = Environments.ToDictionary(e => e.Model.Id);
        foreach (var model in ws.Environments)
        {
            var (current, choice) = (Owner.State.CurrentValues(model.Id), Choice(model.CollectionId));
            if (!environments.Remove(model.Id, out var env)) Environments.Add(new(model, current, choice));
            else if (env.IsDirty) env.Merge(model, current, choice);
            else env.Load(model, current, choice);
        }
        foreach (var gone in environments.Values.Where(e => !e.IsDirty)) Remove(Environments, gone); // an edited one stays: a save writes it again
        MarkActive();
        RefreshNav();
    }

    /// <summary>Takes a set out; the editor moves to its neighbour in the list.</summary>
    void Remove<T>(TrackedCollection<T> from, T set) where T : VariableSetViewModel
    {
        var sets = Nav.OfType<VariableSetViewModel>().ToList();
        var at = sets.IndexOf(set);
        from.Remove(set);
        if (Current == set) Current = sets.Skip(at + 1).FirstOrDefault(s => s is T) ?? sets.Take(Math.Max(at, 0)).LastOrDefault() ?? GlobalSet;
    }

    /// <summary>Discards every edit.</summary>
    public void RevertAll()
    {
        foreach (var set in Sets) set.IsDirty = false;
        LoadFields(Owner);
        IsDirty = false;
    }

    /// <summary>Discards one set's edits; the others keep theirs.</summary>
    [RelayCommand]
    public void Revert(VariableSetViewModel? set)
    {
        if (set is null) return;
        set.IsDirty = false;
        LoadFields(Owner);
        IsDirty = Sets.Any(s => s.IsDirty);
    }

    protected override void OnOtherChange(WorkspaceChanged m)
    {
        if (m.Workspace == Owner && m.Item is EnvironmentModel or WorkspaceInfo or Folder { Parent: null } or null) LoadFields(Owner);
    }

    protected override object SnapshotModel() => new
    {
        Environments = Environments.Select(e => new { e.Model.Id, e.Name, Collection = e.Collection.Id, Variables = e.ToModel(), Current = e.CurrentValues() }).ToList(),
        Collections = Collections.Select(c => new { c.Collection!.Id, Variables = KeyValues.ToModel(c.Variables) }).ToList(),
        Globals = KeyValues.ToModel(Globals),
    };

    // ---- Saving ----

    protected override void SaveCore()
    {
        List<VariableSetViewModel> edited = [.. Sets.Where(s => s.IsDirty)];
        if (edited.Count == 0) return;
        List<object> saved = [];
        foreach (var set in edited)
        {
            if (set is EnvironmentViewModel env) SaveEnvironment(env);
            else SavePlain((PlainVariablesViewModel)set);
            set.IsDirty = false;
            saved.Add(set.Saved(Owner.Workspace));
        }
        Owner.SaveState();
        LoadFields(Owner);
        Owner.VariablesSaved(saved, ChangeKind.Updated, edited.Count == 1 ? $"Update variables of {edited[0].Name}" : $"Update variables of {edited.Count} environments and collections", this);
    }

    void SaveEnvironment(EnvironmentViewModel env)
    {
        var deleted = !Owner.Workspace.Environments.Contains(env.Model); // elsewhere, while it had edits here: written again
        if (deleted || env.Name != env.Model.Name && env.Name.Trim().Length > 0)
        {
            // Rename = new file under the new name, same Id (identity lives inside the file).
            var renamed = Owner.Store.CreateEnvironment(Owner.Workspace, env.Name.Trim() is { Length: > 0 } name ? name : env.Model.Name, env.Model.Folder);
            renamed.Id = env.Model.Id;
            if (!deleted) Owner.Store.Delete(Owner.Workspace, env.Model);
            env.Model = renamed;
        }
        env.NormalizeSecrets();
        env.Model.Variables = env.ToModel();
        env.Model.CollectionId = env.Collection.Id;
        Owner.Store.Save(env.Model);
        ClearState(env.Model.Id);
        foreach (var (key, (value, secret)) in env.CurrentValues()) Owner.State.Set(env.Model.Id, key, value, secret);
    }

    void SavePlain(PlainVariablesViewModel set)
    {
        var variables = KeyValues.ToModel(set.Variables);
        // A value a script set on this computer would hide the one just typed.
        foreach (var key in set.ChangedKeys(variables)) Owner.State.Remove(set.Collection?.Id ?? LocalState.GlobalsScope, key);
        if (set.Collection is { } collection)
        {
            var before = collection.Variables;
            collection.Variables = variables;
            Owner.Store.Save(collection);
            Owner.Tabs.OfType<FolderTabViewModel>().FirstOrDefault(t => t.Item == collection)?.VariablesSaved(before);
        }
        else
        {
            Owner.Workspace.Info.Globals = variables;
            Owner.Store.SaveInfo(Owner.Workspace.Info);
        }
    }

    void ClearState(Guid envId)
    {
        foreach (var key in Owner.State.CurrentValues(envId).Keys.ToList()) Owner.State.Remove(envId, key);
    }

    /// <summary>A model just written to disk: shows it, and tells the rest of the app.</summary>
    void Added(EnvironmentModel model, string message)
    {
        Query = "";
        LoadFields(Owner);
        Selected = Environments.First(e => e.Model.Id == model.Id);
        EditName = true;
        Owner.VariablesSaved([model], ChangeKind.Created, message, this);
    }

    [RelayCommand]
    void Create()
    {
        var model = Owner.Store.CreateEnvironment(Owner.Workspace, "New Environment");
        // Each collection gets its own (the collection in the editor, else the list's, else the one being worked on); the lock box changes it.
        if (((Current as PlainVariablesViewModel)?.Collection ?? Scope ?? Owner.ScopeCollection) is { } collection)
        {
            model.CollectionId = collection.Id;
            Owner.Store.Save(model);
        }
        Added(model, "Add environment");
    }

    [RelayCommand]
    async Task Delete(EnvironmentViewModel? env)
    {
        if (env is null || !await Ui.ConfirmAsync("Delete environment", $"Delete \"{env.Name}\"?", "Delete", danger: true)) return;
        Owner.Store.Delete(Owner.Workspace, env.Model);
        ClearState(env.Model.Id);
        Owner.SaveState();
        env.IsDirty = false; // its edits go with it
        LoadFields(Owner);
        IsDirty = Sets.Any(s => s.IsDirty);
        Owner.VariablesSaved([env.Model], ChangeKind.Deleted, $"Delete environment {env.Name}", this);
    }

    /// <summary>Shows a set in the editor.</summary>
    public void Edit(VariableSetViewModel? set)
    {
        if (set is not null) Current = set;
    }

    /// <summary>Makes it the active environment (or none, when it already is).</summary>
    [RelayCommand]
    void Use(EnvironmentViewModel? env)
    {
        if (env is not null) Owner.SetActiveEnvironment(env.IsActive ? null : env.Model);
    }

    /// <summary>The shared variables of the environment's folder.</summary>
    [RelayCommand]
    Task EditFolder(EnvironmentViewModel? env) => env is { Model.Folder.Length: > 0 } ? Owner.EditEnvironmentFolderVariablesAsync(env.Model.Folder) : Task.CompletedTask;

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
        Added(model, $"Duplicate environment {source.Name}");
    }
}

/// <summary>
/// An environment's menu on the Variables tab. It acts on the tab's copy: the collection lock is an edit saved with Ctrl+S, like
/// the lock box; duplicate and delete hit disk at once, like New.
/// </summary>
public sealed partial class EnvironmentActions(EnvironmentsTabViewModel tab, EnvironmentViewModel env)
{
    WorkspaceViewModel Ws => tab.Owner;
    public string UseHeader => env.IsActive ? "Stop using" : "Set active";
    public string PinHeader => Ws.Pins.IsPinned(Pins.Environment(env.Model.Id)) ? "Unpin" : "Pin to top";
    public bool CanRevert => env.IsDirty;
    public bool HasFolder => env.HasFolder;

    /// <summary>Lock to collection ▸: All collections or one of them, the current choice marked.</summary>
    public IReadOnlyList<MoveTarget> LockTargets =>
        [.. tab.CollectionChoices.Select(c => new MoveTarget((c == env.Collection ? "✓ " : "") + c.Name, new RelayCommand(() => env.Collection = c)))];

    [RelayCommand] void Use() => tab.UseCommand.Execute(env);
    [RelayCommand] void Duplicate() => tab.Duplicate(env);
    [RelayCommand] void Revert() => tab.Revert(env);
    [RelayCommand] Task EditFolder() => tab.EditFolderCommand.ExecuteAsync(env);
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

/// <summary>A caption in the Variables tab's list.</summary>
public sealed record VariableGroup(string Title);

/// <summary>One set of variables on the Variables tab: an environment, a collection's variables or the globals.</summary>
public abstract partial class VariableSetViewModel : ObservableObject, IEditTracked
{
    /// <summary>Set while loading or merging: what changes then is not an edit.</summary>
    private protected bool Loading;

    /// <summary>Has unsaved edits. Only these sets are written by a save.</summary>
    [ObservableProperty] public partial bool IsDirty { get; set; }

    /// <summary>The rows, for the grid.</summary>
    public abstract object Rows { get; }
    public abstract int Count { get; }
    public abstract IEnumerable<string> Keys { get; }

    /// <summary>A row edited here was also changed elsewhere (<see cref="IKeyValueRow.Theirs"/>).</summary>
    public bool HasConflicts => ((IEnumerable<IKeyValueRow>)Rows).Any(r => r.HasConflict);
    public abstract string Name { get; set; }

    /// <summary>The list row's second line ("Shop · staging/eu"); "" for none.</summary>
    public virtual string Caption => "";
    public bool HasCaption => Caption.Length > 0;

    /// <summary>What the values are and who sees them, under the grid.</summary>
    public abstract string Hint { get; }

    public abstract bool IsEdit(string? propertyName);

    /// <summary>The model a save wrote.</summary>
    internal abstract object Saved(Workspace workspace);

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!Loading && IsEdit(e.PropertyName)) IsDirty = true;
        base.OnPropertyChanged(e);
    }

    public override string ToString() => Name; // the row's accessible name
}

/// <summary>The globals (<see cref="Collection"/> null) or a collection's variables: plain shared values.</summary>
public sealed partial class PlainVariablesViewModel : VariableSetViewModel
{
    public PlainVariablesViewModel(Folder? collection)
    {
        Collection = collection;
        Variables.Changed += (_, _) =>
        {
            OnPropertyChanged(nameof(Variables));
            OnPropertyChanged(nameof(Count));
            OnPropertyChanged(nameof(HasConflicts));
        };
    }

    public Folder? Collection { get; private set; }
    public bool IsGlobals => Collection is null;
    public TrackedCollection<KeyValueViewModel> Variables { get; } = [];
    List<KeyValue> _saved = [];

    public override object Rows => Variables;
    public override int Count => Variables.Count;
    public override IEnumerable<string> Keys => Variables.Select(v => v.Key);
    public override string Name { get => Collection?.Name ?? "Globals"; set { } }
    public string Kind => IsGlobals ? "Every request in the workspace" : "Collection variables";
    public override string Hint => IsGlobals
        ? "Below environment and collection variables. Shared with the workspace: keep secrets in an environment."
        : "For this collection's requests, below the environment and above the globals. Shared with the workspace: keep secrets in an environment.";
    public override bool IsEdit(string? propertyName) => propertyName == nameof(Variables);
    internal override object Saved(Workspace workspace) => Collection ?? (object)workspace.Info;

    /// <summary>Takes the saved variables. With edits pending, only rows the user hasn't touched change, and new keys are added.</summary>
    public void Load(Folder? collection, List<KeyValue> model)
    {
        Loading = true;
        try
        {
            var name = Name;
            Collection = collection;
            if (name != Name) OnPropertyChanged(nameof(Name));
            List<KeyValue> fresh = [.. model.Select(k => KeyValueViewModel.From(k).ToModel())]; // a copy: the model changes under us
            if (!IsDirty)
            {
                foreach (var row in Variables) row.Theirs = null;
                if (!Same(KeyValues.ToModel(Variables), fresh)) Variables.ReplaceAll(fresh.Select(KeyValueViewModel.From));
            }
            else
                foreach (var k in fresh)
                {
                    var (before, row) = (_saved.FirstOrDefault(s => s.Key == k.Key), Variables.FirstOrDefault(v => v.Key == k.Key));
                    if (before is null && row is null) Variables.Add(KeyValueViewModel.From(k));
                    else if (before is not null && row is not null && row.Value == before.Value && row.Enabled == before.Enabled) (row.Value, row.Enabled, row.Theirs) = (k.Value, k.Enabled, null);
                    else if (row is not null && k.Value != before?.Value) row.Theirs = k.Value;
                }
            _saved = fresh;
        }
        finally { Loading = false; }
        OnPropertyChanged(nameof(HasConflicts));
    }

    /// <summary>Keys whose value differs from the saved one.</summary>
    internal IEnumerable<string> ChangedKeys(List<KeyValue> now) =>
        now.Where(k => _saved.FirstOrDefault(s => s.Key == k.Key)?.Value != k.Value).Select(k => k.Key);

    internal static bool Same(List<KeyValue> a, List<KeyValue> b) =>
        a.Count == b.Count && a.Zip(b).All(p => (p.First.Key, p.First.Value, p.First.Enabled, p.First.Description ?? "") == (p.Second.Key, p.Second.Value, p.Second.Enabled, p.Second.Description ?? ""));
}

public sealed partial class EnvironmentViewModel : VariableSetViewModel
{
    /// <param name="currentValues">Local current values (secrets included) from <see cref="LocalState"/>.</param>
    public EnvironmentViewModel(EnvironmentModel model, IReadOnlyDictionary<string, string> currentValues, CollectionChoice collection)
    {
        Model = model;
        Load(model, currentValues, collection);
        Variables.Changed += (_, _) =>
        {
            OnPropertyChanged(nameof(Variables));
            OnPropertyChanged(nameof(Count));
            OnPropertyChanged(nameof(HasConflicts));
        };
    }

    readonly HashSet<string> _loadedKeys = [];
    string _loadedName = "";
    CollectionChoice _loadedCollection = CollectionChoice.All;

    static EnvVarViewModel Row(EnvVariable? v, string? current, string? key = null)
    {
        var value = v is null || v.Secret ? "" : v.Value;
        return new EnvVarViewModel
        {
            Enabled = v?.Enabled ?? true, Key = v?.Key ?? key!, Secret = v?.Secret ?? false,
            Value = value, LoadedValue = value, Current = current ?? "", LoadedCurrent = current ?? "",
        };
    }

    /// <summary>Shows the saved state; rows that already match stay as they are (focus, scroll).</summary>
    public void Load(EnvironmentModel model, IReadOnlyDictionary<string, string> current, CollectionChoice collection)
    {
        Loading = true;
        try
        {
            Take(model, collection);
            // Keys a script set that the environment doesn't define yet (pf.environment.set) show up as local-only rows.
            List<EnvVarViewModel> rows = [.. model.Variables.Select(v => Row(v, current.GetValueOrDefault(v.Key))),
                .. current.Where(kv => model.Variables.All(v => v.Key != kv.Key)).Select(kv => Row(null, kv.Value, kv.Key))];
            if (rows.Count == Variables.Count && rows.Zip(Variables).All(p => p.First.SameAs(p.Second)))
                foreach (var row in Variables) (row.LoadedValue, row.LoadedCurrent, row.Theirs) = (row.Value, row.Current, null);
            else Variables.ReplaceAll(rows);
            _loadedKeys.Clear();
            _loadedKeys.UnionWith(Variables.Select(v => v.Key));
        }
        finally { Loading = false; }
        OnPropertyChanged(nameof(HasConflicts));
    }

    void Take(EnvironmentModel model, CollectionChoice collection)
    {
        Model = model;
        Name = _loadedName = model.Name;
        Collection = _loadedCollection = collection;
        OnPropertyChanged(nameof(HasFolder)); // it may have moved
        OnPropertyChanged(nameof(Caption));
        OnPropertyChanged(nameof(HasCaption));
    }

    /// <summary>
    /// Brings what the user hasn't edited (the name, the lock, each row) up to date with <paramref name="model"/> and its
    /// <paramref name="current"/> values, and adds rows for keys that appeared since loading. Edits stay; deleted rows stay deleted.
    /// </summary>
    public void Merge(EnvironmentModel model, IReadOnlyDictionary<string, string> current, CollectionChoice collection)
    {
        Loading = true;
        try
        {
            var (name, choice) = (Name == _loadedName ? model.Name : Name, Collection == _loadedCollection ? collection : Collection);
            Take(model, collection);
            (Name, Collection) = (name, choice);
            foreach (var row in Variables)
            {
                if (row.Current == row.LoadedCurrent) row.Current = row.LoadedCurrent = current.GetValueOrDefault(row.Key) ?? "";
                if (row.Secret || model.Variables.FirstOrDefault(v => v.Key == row.Key) is not { Secret: false } saved || saved.Value == row.LoadedValue) continue;
                if (row.Value == row.LoadedValue) (row.Value, row.Theirs) = (saved.Value, null);
                else row.Theirs = saved.Value;
                row.LoadedValue = saved.Value;
            }
            // A key added here and elsewhere has its row already.
            bool Missing(string key) => _loadedKeys.Add(key) && Variables.All(r => r.Key != key);
            foreach (var v in model.Variables.Where(v => Missing(v.Key))) Variables.Add(Row(v, current.GetValueOrDefault(v.Key)));
            foreach (var (key, value) in current.Where(kv => Missing(kv.Key))) Variables.Add(Row(null, value, key));
        }
        finally { Loading = false; }
        OnPropertyChanged(nameof(HasConflicts));
    }

    public EnvironmentModel Model { get; set; }

    [ObservableProperty] public override partial string Name { get; set; } = "";

    /// <summary>The active environment (the toolbar picker's).</summary>
    [ObservableProperty] public partial bool IsActive { get; set; }

    /// <summary>The collection it's locked to, or <see cref="CollectionChoice.All"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocked), nameof(Lock), nameof(Caption), nameof(HasCaption))]
    public partial CollectionChoice Collection { get; set; } = CollectionChoice.All;

    /// <summary><see cref="Collection"/> for the lock box: ignores the null a combo box pushes while its choices are replaced.</summary>
    public CollectionChoice? Lock
    {
        get => Collection;
        set { if (value is not null) Collection = value; }
    }

    public bool IsLocked => Collection.Id is not null;
    public bool HasFolder => Model.Folder.Length > 0;
    public TrackedCollection<EnvVarViewModel> Variables { get; } = [];

    public override object Rows => Variables;
    public override int Count => Variables.Count;
    public override IEnumerable<string> Keys => Variables.Select(v => v.Key);
    public override string Caption => string.Join(" · ", new[] { IsLocked ? Collection.Name : "", Model.Folder }.Where(s => s.Length > 0));
    public override string Hint => "Initial values are shared with the workspace. Current values stay on this computer and win over them. Secrets are never shared.";
    public override bool IsEdit(string? propertyName) => propertyName is nameof(Name) or nameof(Collection) or nameof(Variables);
    internal override object Saved(Workspace workspace) => Model;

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

public sealed partial class EnvVarViewModel : ObservableObject, IKeyValueRow, IEditTracked
{
    public bool IsEdit(string? propertyName) => propertyName is not (nameof(Theirs) or nameof(HasConflict) or nameof(ConflictTip));

    [ObservableProperty] public partial bool Enabled { get; set; } = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LooksSecret))] public partial string Key { get; set; } = "";

    /// <summary>Initial value: shared through the workspace files.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayValue), nameof(LooksSecret), nameof(HasConflict))]
    public partial string Value { get; set; } = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasConflict), nameof(ConflictTip))] public partial string? Theirs { get; set; }
    public bool HasConflict => !Secret && Theirs is not null && Theirs != Value;
    public string ConflictTip => IKeyValueRow.TipFor(Theirs);

    /// <summary>Not a secret, but named like one (password, token, key…) with an initial value: that value goes to the shared file
    /// and git. The lock toggle shows a warning.</summary>
    public bool LooksSecret => !Secret && Value.Length > 0 && Core.Assistant.AssistantPrompts.IsSecretName(Key);

    /// <summary>Current value: local only; overrides <see cref="Value"/> when set.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayCurrent))]
    public partial string Current { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayValue), nameof(DisplayCurrent), nameof(LooksSecret), nameof(HasConflict))]
    public partial bool Secret { get; set; }

    /// <summary>Values as loaded (or last merged): a row still holding them has no edit, so <see cref="EnvironmentViewModel.Merge"/> may refresh it.</summary>
    internal string LoadedValue { get; set; } = "";
    internal string LoadedCurrent { get; set; } = "";

    internal bool SameAs(EnvVarViewModel o) => (Enabled, Key, Value, Current, Secret) == (o.Enabled, o.Key, o.Value, o.Current, o.Secret);

    /// <summary>Masked when <see cref="Secret"/>; the real value shows only while editing the cell.</summary>
    public string DisplayValue => Mask(Value);
    public string DisplayCurrent => Mask(Current);

    string Mask(string value) => Secret && value.Length > 0 ? "••••••••" : value;
}
