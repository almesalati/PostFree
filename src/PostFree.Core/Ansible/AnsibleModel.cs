using YamlDotNet.RepresentationModel;

namespace PostFree.Core.Ansible;

// The playbook model is the YAML mapping itself: every key of a play or task is kept, in file order, with its node (style and all),
// so keys the builder doesn't know (serial, environment, any_errors_fatal...) survive an edit. Typed accessors read and write the
// keys the builder edits; a key the file didn't have goes in at its usual place (Rank), so files the builder writes read the way
// Ansible's docs write them. Task lists (tasks, block, handlers...) are model lists, written back where their key was.

/// <summary>One key of a play, task or group, with its value (null for a task-list key: the list lives in the model).</summary>
public sealed class YamlEntry(string key, YamlNode? value)
{
    public string Key { get; set; } = key;
    public YamlNode? Value { get; set; } = value;
}

/// <summary>An ordered YAML mapping with typed get/set; new keys go in by <see cref="Rank"/>.</summary>
public abstract class AnsibleMap
{
    public List<YamlEntry> Entries { get; } = [];

    /// <summary>Where a key goes when it's added: after the last existing key of the same or a lower rank.</summary>
    protected abstract int Rank(string key);

    public YamlEntry? Find(string key) => Entries.Find(e => e.Key == key);

    public bool Has(string key) => Find(key) is not null;

    public YamlNode? Get(string key) => Find(key)?.Value;

    /// <summary>Sets, replaces or (null) removes a key, keeping its place.</summary>
    public void Set(string key, YamlNode? value)
    {
        var existing = Find(key);
        if (value is null)
        {
            if (existing is not null) Entries.Remove(existing);
            return;
        }
        if (existing is not null) existing.Value = value;
        else Insert(new YamlEntry(key, value));
    }

    protected void Insert(YamlEntry entry)
    {
        var rank = Rank(entry.Key);
        var at = Entries.FindLastIndex(e => Rank(e.Key) <= rank) + 1;
        Entries.Insert(at, entry);
    }

    public string? GetString(string key) => AnsibleYaml.Scalar(Get(key));

    /// <summary>A string key; empty or null removes it. Unchanged text keeps the node (and its quoting).</summary>
    public void SetString(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { Set(key, null); return; }
        if (GetString(key) == value) return;
        Set(key, AnsibleYaml.Str(value));
    }

    /// <summary>A key whose value is typed YAML (a bool, a number, a Jinja expression...): plain when it can be.</summary>
    public void SetPlain(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { Set(key, null); return; }
        value = value.Trim();
        if (GetString(key) == value) return;
        Set(key, AnsibleYaml.Plain(value));
    }

    /// <summary>A key that holds a string or a list of them (tags, notify, when): its items.</summary>
    public IReadOnlyList<string> GetList(string key) => Get(key) switch
    {
        YamlSequenceNode s => [.. s.Children.Select(AnsibleYaml.Scalar).OfType<string>()],
        YamlScalarNode n when AnsibleYaml.Scalar(n) is { } v => [v],
        _ => [],
    };

    /// <summary>Writes the items: none removes the key, one is a string, more a list. Unchanged items keep the node.</summary>
    public void SetList(string key, IEnumerable<string> items)
    {
        List<string> list = [.. items.Select(i => i.Trim()).Where(i => i.Length > 0)];
        if (GetList(key).SequenceEqual(list)) return;
        Set(key, list.Count switch
        {
            0 => null,
            1 when Get(key) is not YamlSequenceNode => AnsibleYaml.Str(list[0]),
            _ => new YamlSequenceNode(list.Select(i => (YamlNode)AnsibleYaml.Str(i))),
        });
    }

    /// <summary>The mapping as a YAML node, task lists included.</summary>
    public YamlMappingNode ToNode()
    {
        BeforeWrite();
        var map = new YamlMappingNode();
        foreach (var e in Entries)
            if (e.Value is not null || ListOf(e.Key) is not null)
                map.Add(new YamlScalarNode(e.Key) { Style = YamlDotNet.Core.ScalarStyle.Any }, e.Value ?? new YamlSequenceNode(ListOf(e.Key)!.Select(t => (YamlNode)t.ToNode())));
        return map;
    }

    /// <summary>Adds the keys of non-empty task lists that don't have one yet.</summary>
    protected virtual void BeforeWrite() { }

    /// <summary>The task list a list key holds (null for other keys).</summary>
    protected virtual List<AnsibleTask>? ListOf(string key) => null;

    /// <summary>Makes sure a non-empty task list has its key (a new list goes in at its usual place).</summary>
    protected void EnsureListKey(string key, List<AnsibleTask> list)
    {
        if (list.Count > 0 && !Has(key)) Insert(new YamlEntry(key, null));
    }

    static readonly YamlDotNet.Core.ScalarStyle[] Quoted = [YamlDotNet.Core.ScalarStyle.SingleQuoted, YamlDotNet.Core.ScalarStyle.DoubleQuoted];

    internal static string KeyOf(YamlNode key) => AnsibleYaml.Scalar(key) ?? AnsibleYaml.EmitFragment(key);

    internal static bool IsQuoted(YamlNode node) => node is YamlScalarNode s && Quoted.Contains(s.Style);
}

/// <summary>
/// A task, handler or block. <see cref="Module"/> is the key that isn't a task keyword (<c>ansible.builtin.copy</c>, <c>apt</c>...); its
/// value is the arguments (a mapping) or a free-form string (<c>command: ls</c>). A block has <see cref="Block"/> and no module.
/// </summary>
public sealed class AnsibleTask : AnsibleMap
{
    public List<AnsibleTask> Block { get; } = [];
    public List<AnsibleTask> Rescue { get; } = [];
    public List<AnsibleTask> Always { get; } = [];

    /// <summary>Every task keyword Ansible knows: any other key is the module.</summary>
    public static readonly HashSet<string> Keywords =
    [
        "name", "action", "local_action", "args", "async", "poll", "become", "become_user", "become_method", "become_flags", "become_exe",
        "changed_when", "check_mode", "collections", "connection", "debugger", "delegate_facts", "delegate_to", "diff", "environment",
        "failed_when", "ignore_errors", "ignore_unreachable", "loop", "loop_control", "module_defaults", "no_log", "notify", "port",
        "register", "remote_user", "retries", "delay", "until", "run_once", "tags", "throttle", "timeout", "vars", "when", "listen",
        "block", "rescue", "always", "any_errors_fatal",
    ];

    public static bool IsKeyword(string key) => Keywords.Contains(key) || key.StartsWith("with_", StringComparison.Ordinal);

    protected override int Rank(string key) => key switch
    {
        "name" => 0,
        "args" => 11,
        "vars" => 25,
        "when" => 30,
        "loop" or "loop_control" => 31,
        _ when key.StartsWith("with_", StringComparison.Ordinal) => 31,
        "register" => 40,
        "notify" => 41,
        "listen" => 42,
        "tags" => 43,
        "become" or "become_user" or "become_method" => 50,
        "delegate_to" or "run_once" => 52,
        "ignore_errors" or "changed_when" or "failed_when" or "until" or "retries" or "delay" or "no_log" => 60,
        "block" => 90,
        "rescue" => 91,
        "always" => 92,
        _ when !IsKeyword(key) => 10, // the module
        _ => 20,
    };

    protected override List<AnsibleTask>? ListOf(string key) => key switch
    {
        "block" => Block,
        "rescue" => Rescue,
        "always" => Always,
        _ => null,
    };

    public bool IsBlock => Has("block");

    public string? Name { get => GetString("name"); set => SetString("name", value); }

    /// <summary>The module's key (null for a block or a task without one).</summary>
    public string? Module => Entries.Find(e => !IsKeyword(e.Key))?.Key;

    /// <summary>The module's value: a mapping of arguments, a free-form string, or null.</summary>
    public YamlNode? ModuleValue => Module is { } m ? Get(m) : null;

    /// <summary>Changes the module (its arguments are kept), or adds one.</summary>
    public void SetModule(string module, YamlNode? value = null)
    {
        if (Entries.Find(e => !IsKeyword(e.Key)) is { } entry)
        {
            entry.Key = module;
            if (value is not null) entry.Value = value;
        }
        else Insert(new YamlEntry(module, value ?? new YamlMappingNode()));
    }

    /// <summary>
    /// One argument: from the module's mapping, from <c>args:</c>, or (the module's free-form parameter, such as command's
    /// <c>cmd</c>) the free-form string itself.
    /// </summary>
    public YamlNode? GetArg(string name, string? freeForm = null)
    {
        var value = ModuleValue;
        if (value is YamlScalarNode s && AnsibleYaml.Scalar(s) is not null && name == freeForm) return s;
        if (value is YamlMappingNode m && Lookup(m, name) is { } v) return v;
        return Get("args") is YamlMappingNode a ? Lookup(a, name) : null;
    }

    static YamlNode? Lookup(YamlMappingNode map, string name)
    {
        foreach (var (k, v) in map.Children)
            if (AnsibleYaml.Scalar(k) == name) return v;
        return null;
    }

    /// <summary>Sets (null removes) one argument where <see cref="GetArg"/> reads it; a free-form task keeps its form.</summary>
    public void SetArg(string name, YamlNode? value, string? freeForm = null)
    {
        if (Module is not { } module) return;
        var current = ModuleValue;
        if (current is YamlScalarNode s && AnsibleYaml.Scalar(s) is not null)
        {
            if (name == freeForm)
            {
                Set(module, value ?? new YamlMappingNode());
                return;
            }
            var args = Get("args") as YamlMappingNode ?? new YamlMappingNode();
            Put(args, name, value);
            Set("args", args.Children.Count == 0 ? null : args);
            return;
        }
        if (current is not YamlMappingNode map)
        {
            if (value is null) return;
            Set(module, map = new YamlMappingNode());
        }
        if (Get("args") is YamlMappingNode old && Lookup(old, name) is not null && Lookup(map, name) is null)
        {
            Put(old, name, value);
            Set("args", old.Children.Count == 0 ? null : old);
            return;
        }
        Put(map, name, value);
    }

    static void Put(YamlMappingNode map, string name, YamlNode? value)
    {
        YamlNode? key = map.Children.Keys.FirstOrDefault(k => AnsibleYaml.Scalar(k) == name);
        if (value is null)
        {
            if (key is not null) map.Children.Remove(key);
            return;
        }
        if (key is not null) map.Children[key] = value;
        else map.Add(new YamlScalarNode(name), value);
    }

    /// <summary>Every argument by name (free-form string under <paramref name="freeForm"/>, then the mapping, then <c>args:</c>).</summary>
    public IEnumerable<(string Name, YamlNode Value)> Args(string? freeForm = null)
    {
        var value = ModuleValue;
        if (value is YamlScalarNode s && AnsibleYaml.Scalar(s) is not null) yield return (freeForm ?? "_raw_params", s);
        if (value is YamlMappingNode m)
            foreach (var (k, v) in m.Children) yield return (KeyOf(k), v);
        if (Get("args") is YamlMappingNode a)
            foreach (var (k, v) in a.Children) yield return (KeyOf(k), v);
    }

    /// <summary>Every task under this one (block, rescue, always), depth first.</summary>
    public IEnumerable<AnsibleTask> Descendants() => Block.Concat(Rescue).Concat(Always).SelectMany(t => t.Descendants().Prepend(t));

    public static AnsibleTask Parse(YamlMappingNode node)
    {
        var task = new AnsibleTask();
        foreach (var (k, v) in node.Children)
        {
            var key = KeyOf(k);
            if (task.ListOf(key) is { } list && v is YamlSequenceNode or YamlScalarNode { Value: null or "" })
            {
                task.Entries.Add(new(key, null));
                list.AddRange(ParseList(v));
            }
            else task.Entries.Add(new(key, v));
        }
        return task;
    }

    /// <summary>A list of tasks; entries that aren't mappings are skipped.</summary>
    // NOTE: a non-mapping item in a task list (a stray string) is dropped on the next write; Ansible refuses such a file anyway.
    public static List<AnsibleTask> ParseList(YamlNode? node) =>
        node is YamlSequenceNode seq ? [.. seq.Children.OfType<YamlMappingNode>().Select(Parse)] : [];

    protected override void BeforeWrite()
    {
        EnsureListKey("block", Block);
        if (!Has("block") && (Rescue.Count > 0 || Always.Count > 0)) Insert(new YamlEntry("block", null));
        EnsureListKey("rescue", Rescue);
        EnsureListKey("always", Always);
    }

    public AnsibleTask Clone() => Parse((YamlMappingNode)AnsibleYaml.Clone(ToNode()));

    /// <summary>A new task for <paramref name="module"/>; a free-form module starts with an empty string (<c>command: ""</c>).</summary>
    public static AnsibleTask New(string module, string? name = null, bool freeForm = false)
    {
        var t = new AnsibleTask();
        if (name is { Length: > 0 }) t.Name = name;
        t.SetModule(module, freeForm ? AnsibleYaml.Str("") : new YamlMappingNode());
        return t;
    }

    public static AnsibleTask NewBlock(string? name = null)
    {
        var t = new AnsibleTask();
        if (name is { Length: > 0 }) t.Name = name;
        t.Insert(new YamlEntry("block", null));
        return t;
    }
}

/// <summary>A play of a playbook, or (<see cref="ImportPlaybook"/>) a line that imports another playbook.</summary>
public sealed class AnsiblePlay : AnsibleMap
{
    public List<AnsibleTask> PreTasks { get; } = [];
    public List<AnsibleTask> Tasks { get; } = [];
    public List<AnsibleTask> PostTasks { get; } = [];
    public List<AnsibleTask> Handlers { get; } = [];

    public static readonly string[] Sections = ["pre_tasks", "tasks", "post_tasks", "handlers"];

    protected override int Rank(string key) => key switch
    {
        "name" => 0,
        "hosts" => 1,
        "import_playbook" or "ansible.builtin.import_playbook" => 2,
        "gather_facts" => 10,
        "become" or "become_user" or "become_method" => 11,
        "vars_prompt" => 60,
        "vars_files" => 61,
        "vars" => 62,
        "pre_tasks" => 70,
        "roles" => 71,
        "tasks" => 72,
        "post_tasks" => 73,
        "handlers" => 74,
        _ => 20,
    };

    protected override List<AnsibleTask>? ListOf(string key) => key switch
    {
        "pre_tasks" => PreTasks,
        "tasks" => Tasks,
        "post_tasks" => PostTasks,
        "handlers" => Handlers,
        _ => null,
    };

    public List<AnsibleTask> Section(string key) => ListOf(key) ?? throw new ArgumentOutOfRangeException(nameof(key));

    public string? Name { get => GetString("name"); set => SetString("name", value); }
    public string? Hosts { get => GetString("hosts"); set => SetString("hosts", value); }
    public string? ImportPlaybook => GetString("import_playbook") ?? GetString("ansible.builtin.import_playbook");
    public bool IsImport => ImportPlaybook is not null;

    /// <summary>The play's vars (a mapping, created on first set).</summary>
    public YamlMappingNode? Vars => Get("vars") as YamlMappingNode;

    public YamlMappingNode EnsureVars()
    {
        if (Vars is { } v) return v;
        var map = new YamlMappingNode();
        Set("vars", map);
        return map;
    }

    public IReadOnlyList<string> VarsFiles => GetList("vars_files");

    /// <summary>The roles' names (<c>- common</c>, <c>- role: web</c>, <c>- name: web</c>).</summary>
    public IReadOnlyList<string> RoleNames => Get("roles") is YamlSequenceNode seq ? [.. seq.Children.Select(RoleName).OfType<string>()] : [];

    public static string? RoleName(YamlNode node) => node switch
    {
        YamlScalarNode s => AnsibleYaml.Scalar(s),
        YamlMappingNode m => m.Children.FirstOrDefault(kv => AnsibleYaml.Scalar(kv.Key) is "role" or "name").Value is { } v ? AnsibleYaml.Scalar(v) : null,
        _ => null,
    };

    /// <summary>Adds a role by name (a plain string entry), unless the play has it already.</summary>
    public bool AddRole(string role)
    {
        if (RoleNames.Contains(role)) return false;
        if (Get("roles") is not YamlSequenceNode seq) Set("roles", seq = new YamlSequenceNode());
        seq.Add(AnsibleYaml.Str(role));
        return true;
    }

    public static AnsiblePlay Parse(YamlMappingNode node)
    {
        var play = new AnsiblePlay();
        foreach (var (k, v) in node.Children)
        {
            var key = KeyOf(k);
            if (play.ListOf(key) is { } list && v is YamlSequenceNode or YamlScalarNode { Value: null or "" })
            {
                play.Entries.Add(new(key, null));
                list.AddRange(AnsibleTask.ParseList(v));
            }
            else play.Entries.Add(new(key, v));
        }
        return play;
    }

    protected override void BeforeWrite()
    {
        foreach (var s in Sections) EnsureListKey(s, Section(s));
    }

    /// <summary>A new play: name, hosts, and an empty task list.</summary>
    public static AnsiblePlay New(string name, string hosts = "all")
    {
        var p = new AnsiblePlay();
        p.Name = name;
        p.Hosts = hosts;
        p.Insert(new YamlEntry("tasks", null));
        return p;
    }

    /// <summary>Every task of the play, nested ones included (handlers too).</summary>
    public IEnumerable<AnsibleTask> AllTasks() => Sections.SelectMany(s => Section(s)).SelectMany(t => t.Descendants().Prepend(t));
}

/// <summary>A playbook file: its plays (or imports) and the comment block at its top.</summary>
public sealed class AnsiblePlaybook
{
    public List<AnsiblePlay> Plays { get; } = [];
    public string Header { get; set; } = "";

    /// <exception cref="YamlDotNet.Core.YamlException">Not YAML.</exception>
    /// <exception cref="InvalidDataException">YAML, but not a list of plays.</exception>
    public static AnsiblePlaybook Parse(string text)
    {
        var (root, header) = AnsibleYaml.Parse(text);
        var book = new AnsiblePlaybook { Header = header };
        if (root is null) return book;
        if (root is not YamlSequenceNode seq) throw new InvalidDataException("A playbook is a list of plays (each starting with '- name:' or '- hosts:').");
        foreach (var item in seq.Children)
            book.Plays.Add(item is YamlMappingNode m ? AnsiblePlay.Parse(m) : throw new InvalidDataException($"Line {item.Start.Line}: a play is a mapping (name, hosts, tasks...)."));
        return book;
    }

    public string ToYaml() => AnsibleYaml.Emit(new YamlSequenceNode(Plays.Select(p => (YamlNode)p.ToNode())), Header);
}

/// <summary>A task file (a role's tasks/main.yml or handlers/main.yml, an included task list).</summary>
public static class AnsibleTaskFile
{
    public static (List<AnsibleTask> Tasks, string Header) Parse(string text)
    {
        var (root, header) = AnsibleYaml.Parse(text);
        if (root is not null and not YamlSequenceNode) throw new InvalidDataException("A task file is a list of tasks.");
        return (AnsibleTask.ParseList(root), header);
    }

    public static string ToYaml(IEnumerable<AnsibleTask> tasks, string header = "") =>
        AnsibleYaml.Emit(new YamlSequenceNode(tasks.Select(t => (YamlNode)t.ToNode())), header);
}

/// <summary>A vars file (a role's defaults/main.yml or vars/main.yml, a playbook's vars_files): one mapping.</summary>
public static class AnsibleVarsFile
{
    public static (YamlMappingNode Vars, string Header) Parse(string text)
    {
        var (root, header) = AnsibleYaml.Parse(text);
        return root switch
        {
            null => (new YamlMappingNode(), header),
            YamlMappingNode m => (m, header),
            _ => throw new InvalidDataException("A vars file is a mapping of names to values."),
        };
    }

    public static string ToYaml(YamlMappingNode vars, string header = "") => AnsibleYaml.Emit(vars.Children.Count == 0 ? null : vars, header);
}
