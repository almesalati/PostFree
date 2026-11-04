using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ansible;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>A file of a role's templates/ or files/ folder; its text is read when it's selected and saved with the role.</summary>
public sealed partial class AnsibleRoleFile(string folder, string name) : ObservableObject
{
    public string Folder { get; } = folder;
    public string Name { get; } = name;
    public string RelativePath => $"{Folder}/{Name}";
    public bool IsTemplate => Folder == "templates";
    internal string? Text { get; set; }
    internal bool Changed { get; set; }
}

/// <summary>
/// The role editor (<c>ansible/roles/&lt;name&gt;/</c>): its tasks and handlers (the same builder as a play's), defaults and vars,
/// and the files under templates/ and files/ as text. Save writes every part that has content.
/// </summary>
public sealed partial class RoleTabViewModel : AnsibleTabViewModel
{
    AnsibleRole _role = new("");
    readonly HashSet<string> _deleted = new(StringComparer.Ordinal);

    public RoleTabViewModel(WorkspaceViewModel owner, string name) : base(owner, $"{WorkspaceStore.AnsibleRolesDir}/{name}")
    {
        Defaults = new AnsibleVarsViewModel(() => _role.Defaults, map => _role.Defaults = map ?? new(), Edited);
        Vars = new AnsibleVarsViewModel(() => _role.Vars, map => _role.Vars = map ?? new(), Edited);
        Tasks = new(this, [], "Tasks", false);
        Handlers = new(this, [], "Handlers", true);
    }

    public override string Icon => "PuzzlePiece24";
    public string RoleName => Path[(Path.LastIndexOf('/') + 1)..];
    public AnsibleRole Role => _role;

    [ObservableProperty] public partial AnsibleTaskListViewModel Tasks { get; private set; }
    [ObservableProperty] public partial AnsibleTaskListViewModel Handlers { get; private set; }
    public AnsibleVarsViewModel Defaults { get; }
    public AnsibleVarsViewModel Vars { get; }
    public ObservableCollection<AnsibleRoleFile> Files { get; } = [];
    [ObservableProperty] public partial AnsibleRoleFile? SelectedFile { get; set; }
    [ObservableProperty] public partial string FileText { get; set; } = "";
    public bool HasFile => SelectedFile is not null;

    protected override object Model => _role;
    protected override object Read() => Owner.Store.LoadRole(RoleName);
    protected override string? RunTarget => Ansible.Files.FirstOrDefault(f => f.Kind == AnsibleFileKind.Playbook)?.Path;

    protected override string SnapshotOf(object model)
    {
        var role = (AnsibleRole)model;
        return string.Concat(role.Render(_ => true).Select(p => p.Path + "\n" + p.Text)) + string.Join("\n", role.Templates.Concat(role.Files));
    }

    /// <summary>The part on screen: tasks, handlers, defaults or vars (SubTab 0–3), else the tasks.</summary>
    string Part => SubTab switch { 1 => AnsibleRole.HandlersFile, 2 => AnsibleRole.DefaultsFile, 3 => AnsibleRole.VarsFile, _ => AnsibleRole.TasksFile };

    protected override string Render() => _role.Render(_ => true).First(p => p.Path == Part).Text;

    protected override void ApplyYaml(string yaml)
    {
        switch (Part)
        {
            case AnsibleRole.TasksFile or AnsibleRole.HandlersFile:
                var (tasks, header) = AnsibleTaskFile.Parse(yaml);
                var list = Part == AnsibleRole.TasksFile ? _role.Tasks : _role.Handlers;
                list.Clear();
                list.AddRange(tasks);
                _role.Headers[Part] = header;
                RebuildLists();
                break;
            default:
                var (vars, h) = AnsibleVarsFile.Parse(yaml);
                if (Part == AnsibleRole.DefaultsFile) _role.Defaults = vars; else _role.Vars = vars;
                _role.Headers[Part] = h;
                Defaults.Load();
                Vars.Load();
                break;
        }
    }

    protected override void Load(object model)
    {
        _role = (AnsibleRole)model;
        _deleted.Clear();
        RebuildLists();
        Defaults.Load();
        Vars.Load();
        var selected = SelectedFile?.RelativePath;
        Files.Clear();
        foreach (var t in _role.Templates) Files.Add(new("templates", t));
        foreach (var f in _role.Files) Files.Add(new("files", f));
        SelectedFile = Files.FirstOrDefault(f => f.RelativePath == selected);
    }

    void RebuildLists()
    {
        Tasks = new(this, _role.Tasks, "Tasks", false);
        Handlers = new(this, _role.Handlers, "Handlers", true);
    }

    protected override void OnRelocated()
    {
        _role.Name = RoleName;
        OnPropertyChanged(nameof(RoleName));
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName != nameof(SubTab)) return;
        if (IsYamlMode) IsYamlMode = false; // the text was one part's
        Refresh();
    }

    protected override Action Writer()
    {
        var role = _role;
        var store = Owner.Store;
        var dir = Path;
        var parts = role.Render(p => role.Headers.ContainsKey(p) || p == AnsibleRole.TasksFile).ToList();
        List<(string Path, string Text)> files = [.. Files.Where(f => f.Changed && f.Text is not null).Select(f => ($"{dir}/{f.RelativePath}", f.Text!))];
        List<string> deleted = [.. _deleted.Select(d => $"{dir}/{d}")];
        foreach (var f in Files) f.Changed = false;
        _deleted.Clear();
        return () =>
        {
            foreach (var (path, text) in parts) store.SaveAnsible($"{dir}/{path}", text);
            foreach (var (path, text) in files) store.SaveAnsible(path, text);
            foreach (var path in deleted) store.DeleteAnsible(path);
        };
    }

    protected override IReadOnlyList<AnsibleIssue> Validate(AnsibleContext context) => AnsibleValidator.ValidateRole(_role);

    protected override (IEnumerable<string> Vars, IEnumerable<string> Handlers) CompletionNames(AnsibleContext context) =>
        (AnsibleVariables.Keys(_role.Defaults).Concat(AnsibleVariables.Keys(_role.Vars)).Concat(_role.Tasks.SelectMany(t => t.Descendants().Prepend(t)).SelectMany(AnsibleVariables.DefinedBy))
            .Concat(context.InventoryVars.Order(StringComparer.Ordinal)), AnsibleValidator.HandlerNames(_role.Handlers));

    protected override void Reveal(AnsibleIssue issue)
    {
        if (issue.Task is not { } task) return;
        if (Tasks.Reveal(task)) SubTab = 0;
        else if (Handlers.Reveal(task)) SubTab = 1;
    }

    protected override void OnIssuesChanged()
    {
        Tasks?.Mark(Issues);
        Handlers?.Mark(Issues);
    }

    // ---- Templates and files ----

    partial void OnSelectedFileChanged(AnsibleRoleFile? value)
    {
        OnPropertyChanged(nameof(HasFile));
        _ = ShowFileAsync(value);
    }

    bool _showing;

    async Task ShowFileAsync(AnsibleRoleFile? file)
    {
        if (file is null) { SetFileText(""); return; }
        if (file.Text is null)
        {
            var path = $"{Path}/{file.RelativePath}";
            try { file.Text = await Task.Run(() => Owner.Store.ReadAnsible(path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { file.Text = ""; }
        }
        if (ReferenceEquals(SelectedFile, file)) SetFileText(file.Text);
    }

    void SetFileText(string text)
    {
        _showing = true;
        FileText = text;
        _showing = false;
    }

    partial void OnFileTextChanged(string value)
    {
        if (_showing || SelectedFile is not { } f) return;
        f.Text = value;
        f.Changed = true;
        Edited();
    }

    [RelayCommand] Task NewTemplate() => NewFileAsync("templates", "config.conf.j2");
    [RelayCommand] Task NewFile() => NewFileAsync("files", "motd");

    async Task NewFileAsync(string folder, string suggestion)
    {
        if (AnsibleViewModel.CleanName(await Ui.InputAsync(folder == "templates" ? "New template" : "New file",
                folder == "templates" ? "A Jinja2 template in templates/ (the template module's src)." : "A file in files/ (the copy module's src).", "Name", suggestion, "Create")) is not { } name)
            return;
        if (Files.Any(f => f.Folder == folder && f.Name == name)) return;
        var file = new AnsibleRoleFile(folder, name) { Text = "", Changed = true };
        _deleted.Remove(file.RelativePath);
        Files.Add(file);
        SelectedFile = file;
        Edited();
    }

    [RelayCommand]
    void DeleteFile()
    {
        if (SelectedFile is not { } f) return;
        Files.Remove(f);
        _deleted.Add(f.RelativePath);
        SelectedFile = Files.FirstOrDefault();
        Edited();
    }
}
