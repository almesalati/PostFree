using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Ansible;
using YamlDotNet.RepresentationModel;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// One field of a task's form, made from the module's schema: text (with <c>{{ </c> completion), a choice or true/false list, or a
/// multi-line box for lists, mappings and long text. It writes the argument as the parameter's type wants it (true/false and numbers
/// plain, strings quoted when YAML would read them otherwise) and says inline what's wrong.
/// </summary>
public sealed partial class AnsibleParamViewModel : ObservableObject
{
    /// <summary>The first entry of a choice list: the parameter isn't set.</summary>
    public const string NotSet = "(not set)";

    readonly AnsibleTaskEditorViewModel _editor;
    bool _loading;

    internal AnsibleParamViewModel(AnsibleTaskEditorViewModel editor, ModuleParam param)
    {
        _editor = editor;
        Param = param;
        Load();
    }

    public ModuleParam Param { get; }
    public AnsibleCompletions Completions => _editor.Completions;
    public string Label => Param.Required ? Param.Title + " *" : Param.Title;
    public string Help => Param.Aliases.Count == 0 ? Param.Help : $"{Param.Help} (also: {string.Join(", ", Param.Aliases)})";
    public bool IsRequired => Param.Required;
    public bool IsChoice => Param.Type is ParamType.Choice or ParamType.Bool;
    public bool IsMultiline => Param.Type is ParamType.List or ParamType.Dict or ParamType.Raw || Param.Type == ParamType.Str && Param.Name is "content" or "block" or "key"
        || Param.Name == "cmd" && _editor.Schema?.ShortName == "shell";
    public bool IsText => !IsChoice && !IsMultiline;

    public string Placeholder => Param.Default is { } d ? $"default: {d}" : Param.Type switch
    {
        ParamType.Path => "path",
        ParamType.Int => "number",
        ParamType.List => "one per line",
        ParamType.Dict => "name: value, one per line",
        ParamType.Jinja => "text, {{ variable }} for a value",
        _ => "",
    };

    /// <summary>The key it's written under: the alias the task already uses, else the parameter's name.</summary>
    string Key => _editor.Task.GetArg(Param.Name, _editor.Schema?.FreeForm) is not null ? Param.Name
        : Param.Aliases.FirstOrDefault(a => _editor.Task.GetArg(a, _editor.Schema?.FreeForm) is not null) ?? Param.Name;

    [ObservableProperty] public partial string Value { get; set; } = "";
    [ObservableProperty] public partial string? Error { get; private set; }

    /// <summary>The choice list's selection (<see cref="NotSet"/> for none). A null from the list (its items were replaced) is ignored.</summary>
    public string? Choice
    {
        get => Value.Length == 0 ? NotSet : Value;
        set
        {
            if (value is not null) Value = value == NotSet ? "" : value;
        }
    }

    /// <summary>The choice list: not set, the choices (true/false for a bool), and the value it had when the form opened when it's
    /// neither (a Jinja expression). Fixed for the form's life, so the list never re-selects on its own.</summary>
    public IReadOnlyList<string> Options { get; private set; } = [NotSet];

    internal void Load()
    {
        _loading = true;
        Value = Display(_editor.Task.GetArg(Key, _editor.Schema?.FreeForm));
        if (IsChoice)
        {
            IEnumerable<string> choices = Param.Type == ParamType.Bool ? ["true", "false"] : Param.Choices;
            List<string> options = [NotSet, .. choices];
            if (Value.Length > 0 && !options.Contains(Value)) options.Add(Value);
            Options = options;
        }
        Error = Check();
        _loading = false;
        OnPropertyChanged(nameof(Choice));
    }

    partial void OnValueChanged(string value)
    {
        OnPropertyChanged(nameof(Choice));
        if (_loading) return;
        var node = Parse(value);
        if (node is null && Param.Name == _editor.Schema?.FreeForm && _editor.Task.ModuleValue is YamlScalarNode) node = AnsibleYaml.Str(""); // keep `command: ""`
        _editor.Task.SetArg(Key, node, _editor.Schema?.FreeForm);
        Error = Check();
        _editor.Changed();
    }

    string? Check()
    {
        if (Value.Trim().Length == 0)
            return Param.Required && !(Param.Name == "cmd" && _editor.Task.GetArg("argv") is not null) ? "Required" : null;
        return AnsibleValidator.CheckValue(Param, _editor.Task.GetArg(Key, _editor.Schema?.FreeForm)) is { } e ? char.ToUpperInvariant(e[0]) + e[1..] : null;
    }

    /// <summary>What the field shows for the argument's node.</summary>
    string Display(YamlNode? node) => node switch
    {
        null => "",
        YamlScalarNode s => AnsibleYaml.Scalar(s) ?? "",
        YamlSequenceNode q when Param.Type == ParamType.List && q.Children.All(c => c is YamlScalarNode) => string.Join("\n", q.Children.Select(AnsibleYaml.Scalar)),
        _ => AnsibleYaml.ToText(node),
    };

    /// <summary>The argument's node for the field's text (null: not set).</summary>
    YamlNode? Parse(string text)
    {
        var t = text.Trim();
        if (t.Length == 0) return null;
        switch (Param.Type)
        {
            case ParamType.Bool when AnsibleYaml.Bool(t) is { } b:
                return AnsibleYaml.Plain(b ? "true" : "false");
            case ParamType.Int when long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _):
                return AnsibleYaml.Plain(t);
            case ParamType.List when text.Contains('\n'):
                return new YamlSequenceNode(text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Select(l => (YamlNode)AnsibleYaml.Str(l)));
            case ParamType.List when t[0] == '[':
            case ParamType.Dict:
            case ParamType.Raw:
                return AnsibleYaml.FromText(text);
            default:
                return AnsibleYaml.Str(Param.Type == ParamType.Str && IsMultiline ? text.ReplaceLineEndings("\n") : t);
        }
    }
}

/// <summary>
/// The form of one task (or block, or handler): its name, the module's parameters as typed fields, other arguments as rows (a custom
/// module's, or keys the catalog doesn't list), and the Advanced keywords (when, loop, register, notify, tags, become, delegate_to,
/// ignore_errors, changed_when, failed_when, listen). Every edit writes the task model at once.
/// </summary>
public sealed partial class AnsibleTaskEditorViewModel : ObservableObject
{
    readonly Action _changed;
    readonly bool _loading;
    List<string> _otherKeys = [];

    public AnsibleTaskEditorViewModel(AnsibleTask task, Action changed, AnsibleCompletions completions, bool isHandler)
    {
        _loading = true;
        (Task, _changed, Completions, IsHandler) = (task, changed, completions, isHandler);
        Schema = ModuleCatalog.Find(task.Module);
        Params = Schema is null ? [] : [.. Schema.Params.OrderByDescending(p => p.Required).Select(p => new AnsibleParamViewModel(this, p))];
        OtherArgs = new AnsibleVarsViewModel(GetOtherArgs, SetOtherArgs, Changed);
        Name = task.Name ?? "";
        When = string.Join("\n", task.GetList("when"));
        LoopKey = task.Entries.FirstOrDefault(e => e.Key == "loop" || e.Key.StartsWith("with_", StringComparison.Ordinal))?.Key ?? "loop";
        Loop = AnsibleYaml.ToText(task.Get(LoopKey));
        Register = task.GetString("register") ?? "";
        Notify = string.Join(", ", task.GetList("notify"));
        Listen = string.Join(", ", task.GetList("listen"));
        Tags = string.Join(", ", task.GetList("tags"));
        Become = task.GetString("become") ?? "";
        BecomeUser = task.GetString("become_user") ?? "";
        DelegateTo = task.GetString("delegate_to") ?? "";
        IgnoreErrors = task.GetString("ignore_errors") ?? "";
        ChangedWhen = AnsibleYaml.ToText(task.Get("changed_when"));
        FailedWhen = AnsibleYaml.ToText(task.Get("failed_when"));
        _loading = false;
        Errors = CheckTask();
    }

    public AnsibleTask Task { get; }
    public ModuleSchema? Schema { get; }
    public AnsibleCompletions Completions { get; }
    public bool IsHandler { get; }
    public bool IsBlock => Task.IsBlock;
    public bool HasModule => Task.Module is not null;
    public string ModuleTitle => IsBlock ? "Block" : Task.Module ?? "No module";
    public string ModuleSummary => IsBlock ? "Tasks that share the keywords below; rescue runs when one fails, always runs either way."
        : Schema is { } s ? $"{s.Summary} · {s.Collection}" : Task.Module is null ? "Pick a module" : "Custom module: its arguments are name / value rows";
    public bool HasParams => Params.Count > 0;
    public bool ShowOtherArgs => HasModule && (Schema is null || Schema.OpenArgs || !OtherArgs.IsEmpty);
    public string OtherArgsTitle => Schema is null ? "Arguments" : Schema.OpenArgs ? "Variables to set" : "Other arguments";

    public IReadOnlyList<AnsibleParamViewModel> Params { get; }
    public AnsibleVarsViewModel OtherArgs { get; }

    /// <summary>The task's own problems (no module, missing or ill-typed arguments).</summary>
    [ObservableProperty] public partial IReadOnlyList<string> Errors { get; private set; } = [];

    [ObservableProperty] public partial string Name { get; set; } = "";
    /// <summary>Conditions, one per line (all must hold).</summary>
    [ObservableProperty] public partial string When { get; set; } = "";
    /// <summary>The loop keyword the task uses (loop, or with_items etc. in older files).</summary>
    public string LoopKey { get; }
    [ObservableProperty] public partial string Loop { get; set; } = "";
    [ObservableProperty] public partial string Register { get; set; } = "";
    /// <summary>Handler names, comma-separated.</summary>
    [ObservableProperty] public partial string Notify { get; set; } = "";
    [ObservableProperty] public partial string Listen { get; set; } = "";
    [ObservableProperty] public partial string Tags { get; set; } = "";
    [ObservableProperty] public partial string Become { get; set; } = "";
    [ObservableProperty] public partial string BecomeUser { get; set; } = "";
    [ObservableProperty] public partial string DelegateTo { get; set; } = "";
    [ObservableProperty] public partial string IgnoreErrors { get; set; } = "";
    [ObservableProperty] public partial string ChangedWhen { get; set; } = "";
    [ObservableProperty] public partial string FailedWhen { get; set; } = "";

    public static IReadOnlyList<string> BoolOptions { get; } = ["", "true", "false"];

    static IEnumerable<string> Split(string text) => text.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    partial void OnNameChanged(string value) => Edit(() => Task.Name = value.Trim());
    partial void OnWhenChanged(string value) => Edit(() => Task.SetList("when", value.Split('\n')));
    partial void OnLoopChanged(string value) => Edit(() => Task.Set(LoopKey, AnsibleYaml.FromText(value)));
    partial void OnRegisterChanged(string value) => Edit(() => Task.SetString("register", value.Trim()));
    partial void OnNotifyChanged(string value) => Edit(() => Task.SetList("notify", Split(value)));
    partial void OnListenChanged(string value) => Edit(() => Task.SetList("listen", Split(value)));
    partial void OnTagsChanged(string value) => Edit(() => Task.SetList("tags", Split(value)));
    partial void OnBecomeChanged(string value) => Edit(() => Task.SetPlain("become", value));
    partial void OnBecomeUserChanged(string value) => Edit(() => Task.SetString("become_user", value.Trim()));
    partial void OnDelegateToChanged(string value) => Edit(() => Task.SetString("delegate_to", value.Trim()));
    partial void OnIgnoreErrorsChanged(string value) => Edit(() => Task.SetPlain("ignore_errors", value));
    partial void OnChangedWhenChanged(string value) => Edit(() => Task.Set("changed_when", AnsibleYaml.FromText(value)));
    partial void OnFailedWhenChanged(string value) => Edit(() => Task.Set("failed_when", AnsibleYaml.FromText(value)));

    void Edit(Action write)
    {
        if (_loading) return;
        write();
        Changed();
    }

    /// <summary>The model changed: re-check, and tell the tab (dirty, preview, row titles).</summary>
    internal void Changed()
    {
        if (_loading) return;
        Errors = CheckTask();
        _changed();
    }

    List<string> CheckTask() => [.. AnsibleValidator.CheckTask(Task).Select(e => e.Item2)];

    // ---- Arguments outside the schema ----

    YamlMappingNode? GetOtherArgs()
    {
        var map = new YamlMappingNode();
        foreach (var (name, value) in Task.Args(Schema?.FreeForm))
            if (Schema?.Param(name) is null && !(Schema is null && name == "_raw_params"))
                map.Add(name, value);
        _otherKeys = [.. map.Children.Keys.Select(AnsibleMap.KeyOf)];
        return map;
    }

    void SetOtherArgs(YamlMappingNode? map)
    {
        var now = map?.Children.ToDictionary(kv => AnsibleMap.KeyOf(kv.Key), kv => kv.Value) ?? [];
        foreach (var gone in _otherKeys.Where(k => !now.ContainsKey(k))) Task.SetArg(gone, null, Schema?.FreeForm);
        foreach (var (k, v) in now) Task.SetArg(k, v, Schema?.FreeForm);
        _otherKeys = [.. now.Keys];
        OnPropertyChanged(nameof(ShowOtherArgs));
    }
}
