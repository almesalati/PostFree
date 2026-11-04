using YamlDotNet.RepresentationModel;

namespace PostFree.Core.Ansible;

/// <summary>A host under a group of a YAML inventory, with the vars set there (empty: <c>web1:</c>).</summary>
public sealed class AnsibleHost(string name)
{
    public string Name { get; set; } = name;
    public YamlMappingNode Vars { get; set; } = new();
}

/// <summary>
/// A group of a YAML inventory, as written: its hosts, vars and child groups. A group named under several parents appears once per
/// parent here, as in the file (usually with its hosts in one place only).
/// </summary>
public sealed class AnsibleGroup(string name)
{
    public string Name { get; set; } = name;
    public List<AnsibleHost> Hosts { get; } = [];
    public YamlMappingNode Vars { get; set; } = new();
    public List<AnsibleGroup> Children { get; } = [];
    /// <summary>Other keys of the group (kept as read).</summary>
    public List<YamlEntry> Extra { get; } = [];
    /// <summary>The group's keys in file order, so a rewrite keeps it.</summary>
    internal List<string> Order { get; } = [];

    public IEnumerable<AnsibleGroup> Descendants() => Children.SelectMany(c => c.Descendants().Prepend(c));

    public static AnsibleGroup Parse(string name, YamlNode? node)
    {
        var g = new AnsibleGroup(name);
        if (node is not YamlMappingNode map) return g;
        foreach (var (k, v) in map.Children)
        {
            var key = AnsibleMap.KeyOf(k);
            g.Order.Add(key);
            switch (key)
            {
                case "hosts" when v is YamlMappingNode hosts:
                    foreach (var (hk, hv) in hosts.Children)
                        g.Hosts.Add(new AnsibleHost(AnsibleMap.KeyOf(hk)) { Vars = hv as YamlMappingNode ?? new() });
                    break;
                case "hosts" when v is YamlScalarNode { Value: null or "" }:
                    break;
                case "vars" when v is YamlMappingNode vars:
                    g.Vars = vars;
                    break;
                case "children" when v is YamlMappingNode children:
                    foreach (var (ck, cv) in children.Children) g.Children.Add(Parse(AnsibleMap.KeyOf(ck), cv));
                    break;
                case "children" when v is YamlScalarNode { Value: null or "" }:
                    break;
                default:
                    g.Extra.Add(new YamlEntry(key, v));
                    break;
            }
        }
        return g;
    }

    public YamlNode ToNode()
    {
        var map = new YamlMappingNode();
        foreach (var key in Order.Concat(["hosts", "vars", "children"]).Concat(Extra.Select(e => e.Key)).Distinct())
        {
            switch (key)
            {
                case "hosts" when Hosts.Count > 0:
                    var hosts = new YamlMappingNode();
                    foreach (var h in Hosts.DistinctBy(h => h.Name)) hosts.Add(Key(h.Name), h.Vars.Children.Count == 0 ? Null() : h.Vars);
                    map.Add(Key("hosts"), hosts);
                    break;
                case "vars" when Vars.Children.Count > 0:
                    map.Add(Key("vars"), Vars);
                    break;
                case "children" when Children.Count > 0:
                    var children = new YamlMappingNode();
                    foreach (var c in Children.DistinctBy(c => c.Name)) children.Add(Key(c.Name), c.ToNode());
                    map.Add(Key("children"), children);
                    break;
                case "hosts" or "vars" or "children":
                    break;
                default:
                    if (Extra.Find(e => e.Key == key) is { Value: { } v }) map.Add(Key(key), v);
                    break;
            }
        }
        return map.Children.Count == 0 ? Null() : map;
    }

    static YamlScalarNode Key(string name) => new(name) { Style = YamlDotNet.Core.ScalarStyle.Any };
    static YamlScalarNode Null() => new("") { Style = YamlDotNet.Core.ScalarStyle.Plain };
}

/// <summary>A YAML inventory file (<c>ansible/inventory/*.yml</c>): its top-level groups, usually just <c>all</c>.</summary>
public sealed class AnsibleInventory
{
    public List<AnsibleGroup> Groups { get; } = [];
    public string Header { get; set; } = "";

    /// <summary>The <c>all</c> group (created when missing).</summary>
    public AnsibleGroup All
    {
        get
        {
            if (Groups.Find(g => g.Name == "all") is { } all) return all;
            Groups.Insert(0, all = new AnsibleGroup("all"));
            return all;
        }
    }

    public IEnumerable<AnsibleGroup> AllGroups() => Groups.SelectMany(g => g.Descendants().Prepend(g));

    /// <summary>Every host name, once, in file order.</summary>
    public IEnumerable<string> HostNames() => AllGroups().SelectMany(g => g.Hosts).Select(h => h.Name).Distinct(StringComparer.Ordinal);

    /// <summary>Every group name except <c>all</c>, once.</summary>
    public IEnumerable<string> GroupNames() => AllGroups().Select(g => g.Name).Where(n => n != "all").Distinct(StringComparer.Ordinal);

    /// <summary>Every var name set on a group or host.</summary>
    public IEnumerable<string> VarNames() =>
        AllGroups().SelectMany(g => g.Vars.Children.Keys.Concat(g.Hosts.SelectMany(h => h.Vars.Children.Keys))).Select(AnsibleYaml.Scalar).OfType<string>().Distinct(StringComparer.Ordinal);

    /// <exception cref="YamlDotNet.Core.YamlException">Not YAML.</exception>
    /// <exception cref="InvalidDataException">YAML, but not an inventory (a mapping of groups).</exception>
    // NOTE: YAML inventories only; INI inventories and group_vars/ host_vars/ directories are not read (ansible-playbook still
    // reads them at run time). Converting an INI file is `ansible-inventory -i hosts.ini -y --list`.
    public static AnsibleInventory Parse(string text)
    {
        var (root, header) = AnsibleYaml.Parse(text);
        var inv = new AnsibleInventory { Header = header };
        if (root is null) return inv;
        if (root is not YamlMappingNode map) throw new InvalidDataException("A YAML inventory is a mapping of groups, starting with 'all:'.");
        foreach (var (k, v) in map.Children) inv.Groups.Add(AnsibleGroup.Parse(AnsibleMap.KeyOf(k), v));
        return inv;
    }

    public string ToYaml()
    {
        var map = new YamlMappingNode();
        foreach (var g in Groups.DistinctBy(g => g.Name)) map.Add(new YamlScalarNode(g.Name), g.ToNode());
        return AnsibleYaml.Emit(map.Children.Count == 0 ? null : map, Header);
    }

    /// <summary>A new inventory: <c>all</c> with one group holding <paramref name="hosts"/>.</summary>
    public static AnsibleInventory New(string group = "servers", params string[] hosts)
    {
        var inv = new AnsibleInventory();
        var g = new AnsibleGroup(group);
        foreach (var h in hosts) g.Hosts.Add(new AnsibleHost(h));
        inv.All.Children.Add(g);
        return inv;
    }
}

/// <summary>A role (<c>ansible/roles/&lt;name&gt;/</c>): its tasks, handlers, defaults and vars files, and the names of its templates and files.</summary>
public sealed class AnsibleRole(string name)
{
    public string Name { get; set; } = name;
    public List<AnsibleTask> Tasks { get; } = [];
    public List<AnsibleTask> Handlers { get; } = [];
    public YamlMappingNode Defaults { get; set; } = new();
    public YamlMappingNode Vars { get; set; } = new();
    /// <summary>Paths under templates/ and files/ ('/' separated).</summary>
    public List<string> Templates { get; } = [];
    public List<string> Files { get; } = [];
    /// <summary>Leading comment of each YAML file, by its path in the role (tasks/main.yml...).</summary>
    public Dictionary<string, string> Headers { get; } = [];

    public const string TasksFile = "tasks/main.yml", HandlersFile = "handlers/main.yml", DefaultsFile = "defaults/main.yml", VarsFile = "vars/main.yml";

    /// <summary>The role's YAML files and their text, for every part that has content (or a file already).</summary>
    public IEnumerable<(string Path, string Text)> Render(Func<string, bool> exists)
    {
        string H(string p) => Headers.GetValueOrDefault(p, "");
        if (Tasks.Count > 0 || exists(TasksFile)) yield return (TasksFile, AnsibleTaskFile.ToYaml(Tasks, H(TasksFile)));
        if (Handlers.Count > 0 || exists(HandlersFile)) yield return (HandlersFile, AnsibleTaskFile.ToYaml(Handlers, H(HandlersFile)));
        if (Defaults.Children.Count > 0 || exists(DefaultsFile)) yield return (DefaultsFile, AnsibleVarsFile.ToYaml(Defaults, H(DefaultsFile)));
        if (Vars.Children.Count > 0 || exists(VarsFile)) yield return (VarsFile, AnsibleVarsFile.ToYaml(Vars, H(VarsFile)));
    }
}
