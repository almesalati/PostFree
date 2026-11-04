using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ansible;

namespace PostFree.Desktop.ViewModels;

/// <summary>A module the add-task picker offers (a catalog module, or the typed name as a custom one).</summary>
public sealed record AnsibleModuleChoice(string Name, string ShortName, string Summary, string Category, ModuleSchema? Schema)
{
    public bool IsCustom => Schema is null;
}

/// <summary>The add-task picker: fuzzy search over the module catalog; Enter takes the first match, or the typed name as a custom module.</summary>
public sealed partial class AnsibleModulePickerViewModel : ObservableObject
{
    Action<AnsibleModuleChoice>? _pick;

    [ObservableProperty] public partial bool IsOpen { get; private set; }
    [ObservableProperty] public partial string Query { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<AnsibleModuleChoice> Results { get; private set; } = [];
    [ObservableProperty] public partial AnsibleModuleChoice? Selected { get; set; }
    [ObservableProperty] public partial string Title { get; private set; } = "Add task";

    public void Open(string title, Action<AnsibleModuleChoice> pick)
    {
        (_pick, Title) = (pick, title);
        Query = "";
        Search();
        IsOpen = true;
    }

    partial void OnQueryChanged(string value) => Search();

    void Search()
    {
        List<AnsibleModuleChoice> results = [.. ModuleCatalog.Search(Query).Select(m => new AnsibleModuleChoice(m.Name, m.ShortName, m.Summary, m.Category, m))];
        var q = Query.Trim();
        if (q.Length > 0 && ModuleCatalog.Find(q) is null && !q.Contains(' ', StringComparison.Ordinal))
            results.Add(new(q, q, "Custom module: not in the catalog, arguments as name / value rows", "Custom", null));
        Results = results;
        Selected = results.FirstOrDefault();
    }

    [RelayCommand]
    public void Pick(AnsibleModuleChoice? choice)
    {
        if ((choice ?? Selected) is not { } c) return;
        IsOpen = false;
        _pick?.Invoke(c);
    }

    [RelayCommand] public void Cancel() => IsOpen = false;
}

/// <summary>A row of a task list: a task at its nesting depth, or the header of a block's rescue / always part (or of an empty block).</summary>
public sealed partial class AnsibleTaskRow : ObservableObject
{
    internal AnsibleTaskRow(AnsibleTask? task, List<AnsibleTask> list, int depth, string? header = null)
    {
        (Task, List, Depth, Header) = (task, list, depth, header);
    }

    public AnsibleTask? Task { get; }
    /// <summary>The list the task is in (for a header row: the list it heads).</summary>
    internal List<AnsibleTask> List { get; }
    public int Depth { get; }
    public string? Header { get; }
    public bool IsHeader => Task is null;
    public bool IsBlock => Task?.IsBlock == true;
    public bool IsTask => Task is { IsBlock: false };
    public double Indent => Depth * 18;

    public string Title => Header ?? Task!.Name ?? (Task.IsBlock ? "Block" : ModuleCatalog.Find(Task.Module)?.ShortName ?? Task.Module ?? "New task");
    public string Detail => Task is null ? "" : Task.IsBlock ? $"block · {Task.Block.Count} task{(Task.Block.Count == 1 ? "" : "s")}" + (Task.Rescue.Count > 0 ? " · rescue" : "") + (Task.Always.Count > 0 ? " · always" : "")
        : Task.Module is { } m ? (ModuleCatalog.Find(m)?.ShortName ?? m) + Summary(Task) : "no module";

    /// <summary>The first argument worth showing (a path, a name, a command) and the keywords in play.</summary>
    static string Summary(AnsibleTask t)
    {
        var schema = ModuleCatalog.Find(t.Module);
        var first = t.Args(schema?.FreeForm).Select(a => AnsibleYaml.Scalar(a.Value)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var marks = (t.Has("when") ? " · when" : "") + (t.Has("loop") || t.Entries.Any(e => e.Key.StartsWith("with_", StringComparison.Ordinal)) ? " · loop" : "")
            + (t.Has("notify") ? " · notify" : "");
        return (first is null ? "" : " · " + (first.Length > 60 ? first[..60] + "…" : first.ReplaceLineEndings(" "))) + marks;
    }

    [ObservableProperty] public partial bool HasError { get; set; }
    [ObservableProperty] public partial bool HasWarning { get; set; }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Detail));
    }
}

/// <summary>
/// A task list (a play's tasks, pre_tasks, post_tasks or handlers; a role's tasks or handlers) as flat rows with blocks nested: add
/// from the module picker, add a block (and its rescue / always), duplicate, delete, move up / down, drag to reorder (onto a row:
/// before it; onto a block's header: into it). The selected row's form is <see cref="Editor"/>.
/// </summary>
public sealed partial class AnsibleTaskListViewModel : ObservableObject
{
    readonly AnsibleTabViewModel _tab;

    public AnsibleTaskListViewModel(AnsibleTabViewModel tab, List<AnsibleTask> model, string title, bool isHandlers)
    {
        (_tab, Model, Title, IsHandlers) = (tab, model, title, isHandlers);
        Rebuild();
    }

    public List<AnsibleTask> Model { get; }
    public string Title { get; }
    public bool IsHandlers { get; }
    public string AddLabel => IsHandlers ? "Add handler" : "Add task";
    public ObservableCollection<AnsibleTaskRow> Rows { get; } = [];
    public AnsibleModulePickerViewModel Picker { get; } = new();
    [ObservableProperty] public partial AnsibleTaskRow? SelectedRow { get; set; }
    [ObservableProperty] public partial AnsibleTaskEditorViewModel? Editor { get; private set; }
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;
    public bool CanAddRescue => SelectedRow?.IsBlock == true;

    partial void OnSelectedRowChanged(AnsibleTaskRow? value)
    {
        Editor = value?.Task is { } t ? new AnsibleTaskEditorViewModel(t, () => TaskEdited(value), _tab.Completions, IsHandlers) : null;
        OnPropertyChanged(nameof(CanAddRescue));
    }

    void TaskEdited(AnsibleTaskRow row)
    {
        row.Refresh();
        _tab.Edited();
    }

    /// <summary>Rebuilds the rows from the model (after a structural change) and selects <paramref name="select"/>.</summary>
    public void Rebuild(AnsibleTask? select = null)
    {
        var keep = select ?? SelectedRow?.Task;
        Rows.Clear();
        Add(Model, 0);
        IsEmpty = Model.Count == 0;
        var row = keep is null ? null : Rows.FirstOrDefault(r => ReferenceEquals(r.Task, keep));
        if (!ReferenceEquals(row, SelectedRow)) SelectedRow = row;
        else if (row is not null) OnSelectedRowChanged(row); // same task, fresh form
        _tab.MarkIssues();
    }

    void Add(List<AnsibleTask> list, int depth)
    {
        foreach (var t in list)
        {
            Rows.Add(new AnsibleTaskRow(t, list, depth));
            if (!t.IsBlock) continue;
            if (t.Block.Count == 0) Rows.Add(new AnsibleTaskRow(null, t.Block, depth + 1, "Empty block: add or drop tasks here"));
            Add(t.Block, depth + 1);
            if (t.Rescue.Count > 0) { Rows.Add(new AnsibleTaskRow(null, t.Rescue, depth + 1, "rescue (when a task above fails)")); Add(t.Rescue, depth + 1); }
            if (t.Always.Count > 0) { Rows.Add(new AnsibleTaskRow(null, t.Always, depth + 1, "always")); Add(t.Always, depth + 1); }
        }
    }

    /// <summary>Marks rows that have problems.</summary>
    internal void Mark(IReadOnlyList<AnsibleIssue> issues)
    {
        foreach (var r in Rows.Where(r => r.Task is not null))
        {
            r.HasError = issues.Any(i => i.IsError && ReferenceEquals(i.Task, r.Task));
            r.HasWarning = !r.HasError && issues.Any(i => ReferenceEquals(i.Task, r.Task));
        }
    }

    /// <summary>Where a new task goes: after the selected task in its list; into a selected block; at the start of a selected header's list.</summary>
    (List<AnsibleTask> List, int Index) InsertionPoint() => SelectedRow switch
    {
        null => (Model, Model.Count),
        { IsHeader: true } h => (h.List, 0),
        { IsBlock: true, Task: { } b } => (b.Block, b.Block.Count),
        { Task: { } t } r => (r.List, r.List.IndexOf(t) + 1),
        _ => (Model, Model.Count),
    };

    [RelayCommand]
    void AddTask() => Picker.Open(AddLabel, c =>
    {
        var (list, at) = InsertionPoint();
        Insert(list, at, NewTask(c));
    });

    AnsibleTask NewTask(AnsibleModuleChoice c) =>
        AnsibleTask.New(c.Name, IsHandlers ? $"Handle {c.ShortName}" : null, freeForm: c.Schema?.FreeForm is { } ff && c.Schema.Param(ff)?.Required == true);

    [RelayCommand]
    void AddBlock()
    {
        var (list, at) = InsertionPoint();
        Insert(list, at, AnsibleTask.NewBlock("New block"));
    }

    [RelayCommand]
    void AddRescue() => AddTo(b => b.Rescue, "Add a rescue task");

    [RelayCommand]
    void AddAlways() => AddTo(b => b.Always, "Add an always task");

    void AddTo(Func<AnsibleTask, List<AnsibleTask>> part, string title)
    {
        if (SelectedRow is not { IsBlock: true, Task: { } block }) return;
        Picker.Open(title, c =>
        {
            var list = part(block);
            Insert(list, list.Count, NewTask(c));
        });
    }

    /// <summary>Adds a task at <paramref name="at"/> in <paramref name="list"/> and selects it.</summary>
    public void Insert(List<AnsibleTask> list, int at, AnsibleTask task)
    {
        list.Insert(Math.Clamp(at, 0, list.Count), task);
        Rebuild(task);
        _tab.Edited();
    }

    /// <summary>Adds a task for <paramref name="module"/> at the end (tests, scripted building).</summary>
    public AnsibleTask Append(string module)
    {
        var schema = ModuleCatalog.Find(module);
        var task = NewTask(new(module, schema?.ShortName ?? module, "", "", schema));
        SelectedRow = null;
        Insert(Model, Model.Count, task);
        return task;
    }

    [RelayCommand]
    void Delete()
    {
        if (SelectedRow is not { Task: { } t } row) return;
        var index = row.List.IndexOf(t);
        row.List.Remove(t);
        Rebuild(row.List.Count == 0 ? null : row.List[Math.Min(index, row.List.Count - 1)]);
        _tab.Edited();
    }

    [RelayCommand]
    void Duplicate()
    {
        if (SelectedRow is not { Task: { } t } row) return;
        var copy = t.Clone();
        if (copy.Name is { } n) copy.Name = n + " (copy)";
        Insert(row.List, row.List.IndexOf(t) + 1, copy);
    }

    [RelayCommand] void MoveUp() => Step(-1);
    [RelayCommand] void MoveDown() => Step(1);

    void Step(int delta)
    {
        if (SelectedRow is not { Task: { } t } row) return;
        var i = row.List.IndexOf(t);
        var j = i + delta;
        if (j < 0 || j >= row.List.Count) return;
        (row.List[i], row.List[j]) = (row.List[j], row.List[i]);
        Rebuild(t);
        _tab.Edited();
    }

    /// <summary>May <paramref name="dragged"/> be dropped on <paramref name="target"/> (not onto itself or into its own block)?</summary>
    public static bool CanMove(AnsibleTaskRow dragged, AnsibleTaskRow? target)
    {
        if (dragged.Task is not { } t || ReferenceEquals(dragged, target)) return false;
        if (target is null) return true;
        return !(t.IsBlock && (ReferenceEquals(target.Task, t) || t.Descendants().Any(d => ReferenceEquals(d, target.Task)) || OwnsList(t, target.List)));
    }

    static bool OwnsList(AnsibleTask block, List<AnsibleTask> list) =>
        block.Descendants().Prepend(block).Any(b => ReferenceEquals(b.Block, list) || ReferenceEquals(b.Rescue, list) || ReferenceEquals(b.Always, list));

    /// <summary>Drag and drop: <paramref name="dragged"/> goes before <paramref name="target"/> (into a header's list first; the end when null).</summary>
    public void Move(AnsibleTaskRow dragged, AnsibleTaskRow? target)
    {
        if (!CanMove(dragged, target)) return;
        var task = dragged.Task!;
        dragged.List.Remove(task);
        if (target is null) Model.Add(task);
        else if (target.IsHeader) target.List.Insert(0, task);
        else target.List.Insert(target.List.IndexOf(target.Task!), task);
        Rebuild(task);
        _tab.Edited();
    }

    /// <summary>Selects the row of <paramref name="task"/> (an issue was clicked); false when it isn't in this list.</summary>
    public bool Reveal(AnsibleTask task)
    {
        if (Rows.FirstOrDefault(r => ReferenceEquals(r.Task, task)) is not { } row) return false;
        SelectedRow = row;
        return true;
    }

    /// <summary>The handler names (and listen topics) of this list, for notify completion.</summary>
    public IEnumerable<string> HandlerNames() => AnsibleValidator.HandlerNames(Model);
}
