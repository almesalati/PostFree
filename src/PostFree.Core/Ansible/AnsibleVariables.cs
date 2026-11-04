using YamlDotNet.RepresentationModel;

namespace PostFree.Core.Ansible;

/// <summary>
/// Which variables Jinja text refers to (<c>{{ app_port }}</c>, <c>{% for u in users %}</c>, a <c>when:</c> expression), and which a play
/// defines (its vars, the inventory's, its roles' defaults and vars, registered results, set_fact, loop variables, Ansible's own).
/// Used for the "undefined variable" warning and for <c>{{ </c> completion.
/// </summary>
// NOTE: a tokenizer, not a Jinja parser: names after '.' or '|', before '(' and after 'is' are skipped, loop and set targets are
// local. Good enough for a warning; it can miss a variable built with vars[...] or flag one defined by a lookup at run time.
public static class AnsibleVariables
{
    static readonly HashSet<string> JinjaWords =
    [
        "and", "or", "not", "in", "is", "if", "else", "elif", "endif", "for", "endfor", "set", "endset", "true", "false", "none", "True", "False",
        "None", "loop", "recursive", "block", "endblock", "macro", "endmacro", "call", "endcall", "with", "endwith", "without", "context",
        "import", "include", "from", "as", "raw", "endraw", "filter", "endfilter", "do", "break", "continue", "super", "self", "varargs", "kwargs",
    ];

    /// <summary>Variables every play has: Ansible's magic variables, facts (<c>ansible_*</c>) and Jinja globals.</summary>
    public static readonly HashSet<string> Magic =
    [
        "hostvars", "groups", "group_names", "inventory_hostname", "inventory_hostname_short", "inventory_dir", "inventory_file", "play_hosts",
        "playbook_dir", "role_path", "role_name", "role_names", "omit", "item", "vars", "environment", "lookup", "query", "q", "now", "range",
        "dict", "lipsum", "cycler", "joiner", "namespace", "undef", "zip",
    ];

    public static bool IsKnown(string name) => Magic.Contains(name) || name.StartsWith("ansible_", StringComparison.Ordinal);

    /// <summary>The variables a templated string uses (inside <c>{{ }}</c> and <c>{% %}</c>).</summary>
    public static IEnumerable<string> InTemplate(string text)
    {
        if (!text.Contains("{{", StringComparison.Ordinal) && !text.Contains("{%", StringComparison.Ordinal)) yield break;
        HashSet<string> local = [];
        var i = 0;
        while (i < text.Length - 1)
        {
            if (text[i] == '{' && text[i + 1] is '{' or '%')
            {
                var close = text[i + 1] == '{' ? "}}" : "%}";
                var end = text.IndexOf(close, i + 2, StringComparison.Ordinal);
                if (end < 0) end = text.Length;
                foreach (var name in InExpression(text[(i + 2)..end], local)) yield return name;
                i = end + 2;
            }
            else i++;
        }
    }

    /// <summary>The variables a bare expression uses (<c>when:</c>, <c>changed_when:</c>, <c>that:</c>).</summary>
    public static IEnumerable<string> InExpression(string expr) => InExpression(expr, []);

    static IEnumerable<string> InExpression(string expr, HashSet<string> local)
    {
        string? prevWord = null;
        var prev = ' ';
        var declaring = false; // after "for" (until "in") or "set" (until "="): names being declared
        for (var i = 0; i < expr.Length;)
        {
            var c = expr[i];
            if (c is '\'' or '"')
            {
                var end = expr.IndexOf(c, i + 1);
                i = end < 0 ? expr.Length : end + 1;
                prev = c;
                prevWord = null;
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < expr.Length && (char.IsLetterOrDigit(expr[i]) || expr[i] == '_')) i++;
                var word = expr[start..i];
                var j = i;
                while (j < expr.Length && expr[j] == ' ') j++;
                var call = j < expr.Length && expr[j] == '(';
                if (word is "for" or "set") declaring = true;
                else if (declaring && word == "in") declaring = false;
                else if (declaring) local.Add(word);
                else if (prev is not '.' and not '|' && prevWord is not "is" && !(prevWord == "not" && IsTestContext(expr, start)) && !call
                         && !JinjaWords.Contains(word) && !local.Contains(word) && !IsGuarded(expr, i))
                    yield return word;
                prevWord = word;
                prev = 'a';
                continue;
            }
            if (char.IsDigit(c))
            {
                while (i < expr.Length && (char.IsLetterOrDigit(expr[i]) || expr[i] is '.' or '_')) i++;
                prev = '0';
                prevWord = null;
                continue;
            }
            if (c == '=' && declaring && (i + 1 >= expr.Length || expr[i + 1] != '=')) declaring = false;
            if (!char.IsWhiteSpace(c))
            {
                prev = c;
                prevWord = null;
            }
            i++;
        }
    }

    /// <summary>
    /// Does the name ending at <paramref name="end"/> (with any <c>.attr</c> / <c>[key]</c> after it) get tested for being defined or
    /// given a default (<c>x is defined</c>, <c>x.y | default('')</c>)? Then using it undefined is intended.
    /// </summary>
    static bool IsGuarded(string expr, int end)
    {
        var i = end;
        while (i < expr.Length)
        {
            if (expr[i] == '.' && i + 1 < expr.Length && (char.IsLetter(expr[i + 1]) || expr[i + 1] == '_'))
            {
                i++;
                while (i < expr.Length && (char.IsLetterOrDigit(expr[i]) || expr[i] == '_')) i++;
            }
            else if (expr[i] == '[' && expr.IndexOf(']', i) is var close and > 0) i = close + 1;
            else break;
        }
        var rest = expr.AsSpan(i).TrimStart();
        if (rest.StartsWith("is ", StringComparison.Ordinal))
        {
            var test = rest[3..].TrimStart();
            if (test.StartsWith("not ", StringComparison.Ordinal)) test = test[4..].TrimStart();
            return test.StartsWith("defined", StringComparison.Ordinal) || test.StartsWith("undefined", StringComparison.Ordinal);
        }
        if (!rest.StartsWith("|", StringComparison.Ordinal)) return false;
        var filter = rest[1..].TrimStart();
        return filter.StartsWith("default", StringComparison.Ordinal) || filter.StartsWith("d(", StringComparison.Ordinal) || filter.StartsWith("d ", StringComparison.Ordinal);
    }

    /// <summary>Is the "not" before <paramref name="at"/> part of "is not"?</summary>
    static bool IsTestContext(string expr, int at)
    {
        var before = expr[..at].TrimEnd();
        return before.EndsWith("is not", StringComparison.Ordinal);
    }

    /// <summary>The variables a task's own keys define for later tasks: register, set_fact keys, include_vars' name, loop_var.</summary>
    public static IEnumerable<string> DefinedBy(AnsibleTask task)
    {
        if (task.GetString("register") is { } reg) yield return reg;
        var schema = ModuleCatalog.Find(task.Module);
        if (schema?.Name == "ansible.builtin.set_fact")
            foreach (var (name, _) in task.Args(schema.FreeForm))
                if (name != "cacheable") yield return name;
        if (schema?.Name == "ansible.builtin.include_vars" && AnsibleYaml.Scalar(task.GetArg("name")) is { } n) yield return n;
        if (task.Get("loop_control") is YamlMappingNode lc)
            foreach (var (k, v) in lc.Children)
                if (AnsibleYaml.Scalar(k) is "loop_var" or "index_var" && AnsibleYaml.Scalar(v) is { } lv) yield return lv;
        if (task.Get("vars") is YamlMappingNode vars)
            foreach (var k in vars.Children.Keys) if (AnsibleYaml.Scalar(k) is { } kn) yield return kn;
    }

    /// <summary>Every string in a value (scalars of lists and mappings too), for scanning templates.</summary>
    public static IEnumerable<string> Strings(YamlNode? node) => node switch
    {
        YamlScalarNode s when s.Value is { } v => [v],
        YamlSequenceNode q => q.Children.SelectMany(Strings),
        YamlMappingNode m => m.Children.Values.SelectMany(Strings),
        _ => [],
    };

    /// <summary>The keys of a vars mapping.</summary>
    public static IEnumerable<string> Keys(YamlMappingNode? map) => map?.Children.Keys.Select(AnsibleYaml.Scalar).OfType<string>() ?? [];
}
