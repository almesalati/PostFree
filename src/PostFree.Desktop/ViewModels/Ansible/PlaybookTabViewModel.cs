using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ansible;
using YamlDotNet.RepresentationModel;

namespace PostFree.Desktop.ViewModels;

/// <summary>A role a play applies (by name; a role entry with its own keys keeps them).</summary>
public sealed partial class AnsiblePlayRole(PlayViewModel play, string name)
{
    public string Name { get; } = name;
    [RelayCommand] void Remove() => play.RemoveRole(Name);
}

/// <summary>
/// One play of the playbook editor: its header fields (name, hosts, become, gather_facts), vars, vars_files, roles, and its four
/// task lists (pre_tasks, tasks, post_tasks, handlers). An import line (<c>import_playbook</c>) only shows what it imports.
/// </summary>
public sealed partial class PlayViewModel : ObservableObject
{
    readonly PlaybookTabViewModel _tab;
    readonly bool _loading;

    public PlayViewModel(PlaybookTabViewModel tab, AnsiblePlay model)
    {
        _loading = true;
        (_tab, Model) = (tab, model);
        Name = model.Name ?? "";
        Hosts = model.Hosts ?? "";
        Become = model.GetString("become") ?? "";
        BecomeUser = model.GetString("become_user") ?? "";
        GatherFacts = model.GetString("gather_facts") ?? "";
        VarsFiles = string.Join("\n", model.VarsFiles);
        Vars = new AnsibleVarsViewModel(() => Model.Vars, map => Model.Set("vars", map), tab.Edited);
        Lists = [new(tab, model.PreTasks, "Pre-tasks", false), new(tab, model.Tasks, "Tasks", false), new(tab, model.PostTasks, "Post-tasks", false),
            new(tab, model.Handlers, "Handlers", true)];
        _loading = false;
        Section = model.PreTasks.Count > 0 && model.Tasks.Count == 0 ? 0 : 1;
        ShowSettings = !model.AllTasks().Any(); // a new play starts with its settings; one with tasks with its task list
        RefreshRoles();
    }

    public AnsiblePlay Model { get; }
    public bool IsImport => Model.IsImport;
    public string ImportPlaybook => Model.ImportPlaybook ?? "";
    public string Title => IsImport ? $"import {ImportPlaybook}" : Name.Length > 0 ? Name : $"Play on {Hosts}";
    public string Detail => IsImport ? "import_playbook" : $"hosts: {Hosts} · {Model.Tasks.Count} task{(Model.Tasks.Count == 1 ? "" : "s")}" + (Model.RoleNames.Count > 0 ? $" · {Model.RoleNames.Count} role(s)" : "");

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Hosts { get; set; } = "";
    [ObservableProperty] public partial string Become { get; set; } = "";
    [ObservableProperty] public partial string BecomeUser { get; set; } = "";
    [ObservableProperty] public partial string GatherFacts { get; set; } = "";
    /// <summary>One file per line.</summary>
    [ObservableProperty] public partial string VarsFiles { get; set; } = "";
    [ObservableProperty] public partial string NewRole { get; set; } = "";
    /// <summary>The play settings section is open.</summary>
    [ObservableProperty] public partial bool ShowSettings { get; set; }
    [ObservableProperty] public partial IReadOnlyList<AnsiblePlayRole> Roles { get; private set; } = [];

    public AnsibleVarsViewModel Vars { get; }

    /// <summary>pre_tasks, tasks, post_tasks, handlers.</summary>
    public IReadOnlyList<AnsibleTaskListViewModel> Lists { get; }
    public static IReadOnlyList<string> SectionNames { get; } = ["Pre-tasks", "Tasks", "Post-tasks", "Handlers"];

    /// <summary>The task list shown (index into <see cref="Lists"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Current))]
    public partial int Section { get; set; } = 1;

    public AnsibleTaskListViewModel Current => Lists[Math.Clamp(Section, 0, Lists.Count - 1)];

    partial void OnNameChanged(string value) => Edit(() => Model.Name = value.Trim());
    partial void OnHostsChanged(string value) => Edit(() => Model.Hosts = value.Trim());
    partial void OnBecomeChanged(string value) => Edit(() => Model.SetPlain("become", value));
    partial void OnBecomeUserChanged(string value) => Edit(() => Model.SetString("become_user", value.Trim()));
    partial void OnGatherFactsChanged(string value) => Edit(() => Model.SetPlain("gather_facts", value));
    partial void OnVarsFilesChanged(string value) => Edit(() =>
    {
        List<string> files = [.. value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        if (Model.VarsFiles.SequenceEqual(files)) return;
        Model.Set("vars_files", files.Count == 0 ? null : new YamlSequenceNode(files.Select(f => (YamlNode)AnsibleYaml.Str(f))));
    });

    void Edit(Action write)
    {
        if (_loading) return;
        write();
        RefreshTitle();
        _tab.Edited();
    }

    internal void RefreshTitle()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Detail));
    }

    void RefreshRoles() => Roles = [.. Model.RoleNames.Select(r => new AnsiblePlayRole(this, r))];

    [RelayCommand]
    void AddRoleNamed()
    {
        if (AddRole(NewRole.Trim())) NewRole = "";
    }

    public bool AddRole(string role)
    {
        if (role.Length == 0 || IsImport || !Model.AddRole(role)) return false;
        RefreshRoles();
        Edit(() => { });
        return true;
    }

    internal void RemoveRole(string role)
    {
        if (Model.Get("roles") is not YamlSequenceNode seq) return;
        var entry = seq.Children.FirstOrDefault(n => AnsiblePlay.RoleName(n) == role);
        if (entry is null) return;
        seq.Children.Remove(entry);
        if (seq.Children.Count == 0) Model.Set("roles", null);
        RefreshRoles();
        Edit(() => { });
    }

    /// <summary>The workspace's roles, for the add-role box.</summary>
    public IEnumerable<string> RoleChoices => _tab.Ansible.RoleNames;
}

/// <summary>
/// The playbook editor: the plays (add, delete, reorder), the selected play's fields and task lists, the module picker and task form,
/// the YAML preview, and validation. The file is <c>ansible/&lt;name&gt;.yml</c>, written as plain Ansible YAML.
/// </summary>
public sealed partial class PlaybookTabViewModel : AnsibleTabViewModel
{
    AnsiblePlaybook _book = new();

    public PlaybookTabViewModel(WorkspaceViewModel owner, string path) : base(owner, path) { }

    public override string Icon => "DocumentBulletList24";
    public AnsiblePlaybook Playbook => _book;
    public ObservableCollection<PlayViewModel> Plays { get; } = [];
    [ObservableProperty] public partial PlayViewModel? SelectedPlay { get; set; }

    protected override object Model => _book;
    protected override object Read() => AnsiblePlaybook.Parse(Owner.Store.ReadAnsible(Path));
    protected override string SnapshotOf(object model) => ((AnsiblePlaybook)model).ToYaml();
    protected override string Render() => _book.ToYaml();
    protected override string? RunTarget => Path;

    protected override void Load(object model)
    {
        var index = SelectedPlay is { } p ? Plays.IndexOf(p) : 0;
        _book = (AnsiblePlaybook)model;
        Plays.Clear();
        foreach (var play in _book.Plays) Plays.Add(new PlayViewModel(this, play));
        SelectedPlay = Plays.Count == 0 ? null : Plays[Math.Clamp(index, 0, Plays.Count - 1)];
    }

    protected override void ApplyYaml(string yaml) => Load(AnsiblePlaybook.Parse(yaml));

    protected override Action Writer()
    {
        var (path, text, store) = (Path, Render(), Owner.Store);
        return () => store.SaveAnsible(path, text);
    }

    protected override IReadOnlyList<AnsibleIssue> Validate(AnsibleContext context) => AnsibleValidator.Validate(_book, context);

    protected override (IEnumerable<string> Vars, IEnumerable<string> Handlers) CompletionNames(AnsibleContext context)
    {
        var play = SelectedPlay?.Model;
        IEnumerable<string> vars = play is null ? [] : AnsibleVariables.Keys(play.Vars).Concat(play.AllTasks().SelectMany(AnsibleVariables.DefinedBy))
            .Concat(play.RoleNames.Where(context.Roles.ContainsKey).SelectMany(r => AnsibleVariables.Keys(context.Roles[r].Defaults).Concat(AnsibleVariables.Keys(context.Roles[r].Vars))));
        IEnumerable<string> handlers = play is null ? [] : AnsibleValidator.HandlerNames(play.Handlers.Concat(play.RoleNames.Where(context.Roles.ContainsKey).SelectMany(r => context.Roles[r].Handlers)));
        return (vars.Concat(context.InventoryVars.Order(StringComparer.Ordinal)), handlers);
    }

    protected override void OnIssuesChanged()
    {
        foreach (var play in Plays)
        {
            foreach (var list in play.Lists) list.Mark(Issues);
            play.RefreshTitle();
        }
    }

    partial void OnSelectedPlayChanged(PlayViewModel? value) => Refresh();

    // ---- Plays ----

    [RelayCommand]
    void AddPlay()
    {
        var play = AnsiblePlay.New($"Play {_book.Plays.Count(p => !p.IsImport) + 1}");
        _book.Plays.Add(play);
        var vm = new PlayViewModel(this, play);
        Plays.Add(vm);
        SelectedPlay = vm;
        Edited();
    }

    [RelayCommand]
    async Task DeletePlay(PlayViewModel? play)
    {
        if ((play ?? SelectedPlay) is not { } p) return;
        if (p.Model.AllTasks().Any() && !await Ui.ConfirmAsync("Delete play", $"Delete the play \"{p.Title}\" and its tasks?", "Delete", danger: true)) return;
        var index = Plays.IndexOf(p);
        _book.Plays.Remove(p.Model);
        Plays.Remove(p);
        SelectedPlay = Plays.Count == 0 ? null : Plays[Math.Min(index, Plays.Count - 1)];
        Edited();
    }

    [RelayCommand] void MovePlayUp() => StepPlay(-1);
    [RelayCommand] void MovePlayDown() => StepPlay(1);

    void StepPlay(int delta)
    {
        if (SelectedPlay is not { } p) return;
        var i = Plays.IndexOf(p);
        var j = i + delta;
        if (j < 0 || j >= Plays.Count) return;
        (_book.Plays[i], _book.Plays[j]) = (_book.Plays[j], _book.Plays[i]);
        Plays.Move(i, j);
        SelectedPlay = p;
        Edited();
    }

    /// <summary>Adds a role to the selected play (or the first one): a role dropped on the playbook in the pane.</summary>
    public void AddRole(string role) => (SelectedPlay is { IsImport: false } s ? s : Plays.FirstOrDefault(p => !p.IsImport))?.AddRole(role);

    /// <summary>An issue was clicked: selects its play, task list and task.</summary>
    protected override void Reveal(AnsibleIssue issue)
    {
        if (issue.Play < 0 || issue.Play >= Plays.Count) return;
        var play = Plays[issue.Play];
        SelectedPlay = play;
        if (issue.Task is not { } task) return;
        for (var i = 0; i < play.Lists.Count; i++)
            if (play.Lists[i].Reveal(task))
            {
                play.Section = i;
                return;
            }
    }

    [RelayCommand] Task Export() => Ansible.ExportAsync(Path);
}
