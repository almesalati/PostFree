using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ansible;
using YamlDotNet.RepresentationModel;

namespace PostFree.Desktop.ViewModels;

/// <summary>A name / value row of a vars editor. The value is YAML as typed (<c>8080</c>, <c>"8080"</c>, <c>[a, b]</c>, several lines).</summary>
public sealed partial class AnsibleVarRow : ObservableObject
{
    readonly AnsibleVarsViewModel _owner;
    readonly bool _loading;

    internal AnsibleVarRow(AnsibleVarsViewModel owner, string key, YamlNode? node)
    {
        _owner = owner;
        _loading = true;
        Key = key;
        Node = node;
        Value = AnsibleYaml.ToText(node);
        _loading = false;
    }

    /// <summary>The value's node: the one read from the file until the text changes, so its quoting stays.</summary>
    internal YamlNode? Node { get; private set; }

    [ObservableProperty] public partial string Key { get; set; } = "";
    [ObservableProperty] public partial string Value { get; set; } = "";

    partial void OnKeyChanged(string value)
    {
        if (!_loading) _owner.Commit();
    }

    partial void OnValueChanged(string value)
    {
        if (_loading) return;
        Node = AnsibleYaml.FromText(value);
        _owner.Commit();
    }

    [RelayCommand] void Remove() => _owner.Remove(this);
}

/// <summary>
/// Editable vars (a play's vars, a group's or host's, a role's defaults and vars, a custom module's arguments): rows written back to
/// the mapping on every edit, unchanged values keeping their node.
/// </summary>
public sealed partial class AnsibleVarsViewModel : ObservableObject
{
    readonly Func<YamlMappingNode?> _get;
    readonly Action<YamlMappingNode?> _set;
    readonly Action _changed;
    bool _loading;

    public AnsibleVarsViewModel(Func<YamlMappingNode?> get, Action<YamlMappingNode?> set, Action changed)
    {
        (_get, _set, _changed) = (get, set, changed);
        Load();
    }

    public ObservableCollection<AnsibleVarRow> Rows { get; } = [];
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;

    public IEnumerable<string> Keys => Rows.Select(r => r.Key.Trim()).Where(k => k.Length > 0);

    /// <summary>Shows the mapping as it is now.</summary>
    public void Load()
    {
        _loading = true;
        Rows.Clear();
        if (_get() is { } map)
            foreach (var (k, v) in map.Children) Rows.Add(new AnsibleVarRow(this, AnsibleMap.KeyOf(k), v));
        IsEmpty = Rows.Count == 0;
        _loading = false;
    }

    [RelayCommand] void AddRow() => Add();

    public AnsibleVarRow Add(string key = "", string value = "")
    {
        var row = new AnsibleVarRow(this, "", null);
        Rows.Add(row);
        IsEmpty = false;
        if (value.Length > 0) row.Value = value;
        if (key.Length > 0) row.Key = key;
        return row;
    }

    internal void Remove(AnsibleVarRow row)
    {
        Rows.Remove(row);
        IsEmpty = Rows.Count == 0;
        Commit();
    }

    /// <summary>Writes the rows (named ones, the first of a repeated name) back as the mapping.</summary>
    internal void Commit()
    {
        if (_loading) return;
        var map = new YamlMappingNode();
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var row in Rows)
        {
            var key = row.Key.Trim();
            if (key.Length == 0 || !seen.Add(key)) continue;
            map.Add(new YamlScalarNode(key), row.Node ?? new YamlScalarNode("") { Style = YamlDotNet.Core.ScalarStyle.Plain });
        }
        _set(map.Children.Count == 0 ? null : map);
        _changed();
    }
}
