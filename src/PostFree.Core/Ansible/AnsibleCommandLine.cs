using System.Text;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace PostFree.Core.Ansible;

/// <summary>One ansible-playbook run: what to run, against what, and the secrets it needs (never put on a command line).</summary>
public sealed record AnsibleRunRequest
{
    /// <summary>The workspace's ansible/ folder on this machine (the run's working directory).</summary>
    public required string ProjectDir { get; init; }
    /// <summary>The playbook, relative to <see cref="ProjectDir"/> ('/' separated).</summary>
    public required string Playbook { get; init; }
    /// <summary>An inventory file relative to <see cref="ProjectDir"/>, or a host list ("web1,web2,"); null: Ansible's default.</summary>
    public string? Inventory { get; init; }
    public string? Limit { get; init; }
    public string? Tags { get; init; }
    public string? SkipTags { get; init; }
    /// <summary>Extra variables: a YAML or JSON mapping, or <c>name=value</c> lines.</summary>
    public string? ExtraVars { get; init; }
    /// <summary>Dry run: <c>--check --diff</c>.</summary>
    public bool Check { get; init; }
    /// <summary>0–4: the number of <c>-v</c>.</summary>
    public int Verbosity { get; init; }
    public string? BecomePassword { get; init; }
    public string? VaultPassword { get; init; }
    /// <summary>A generated inventory (one line of JSON, e.g. from the saved hosts), passed like the secrets: on stdin into the temp directory.</summary>
    public string? InventoryJson { get; init; }
}

/// <summary>
/// Builds the POSIX shell script a run executes on the control node (this machine, a WSL distro, later a host over SSH). The script
/// holds no secret: extra vars, the become password and the vault password arrive on its stdin, one line each, and go into files
/// in a private temp directory (umask 077, removed on exit) that ansible-playbook reads with <c>-e @file</c> and
/// <c>--vault-password-file</c>. That way no secret is in a process's arguments (which every user of the machine can list) or in the
/// workspace.
/// </summary>
// NOTE: a run killed hard (SIGKILL, power loss) leaves its temp directory (mode 0700, in /tmp) behind until the next reboot; a
// cancel sends TERM first so the script's trap removes it.
public static class AnsibleCommandLine
{
    /// <summary>The line the script prints first: its shell's pid, for cancelling the run on the control node.</summary>
    public const string PidMarker = "@@postfree pid ", MissingMarker = "@@postfree missing-ansible";

    /// <summary>ansible-playbook's environment: plain output the results view can parse, streamed, roles from ansible/roles.</summary>
    public static IReadOnlyList<(string Name, string Value)> Environment(string rolesPath) =>
    [
        ("ANSIBLE_NOCOLOR", "1"), ("ANSIBLE_FORCE_COLOR", "0"), ("PYTHONUNBUFFERED", "1"), ("ANSIBLE_STDOUT_CALLBACK", "default"),
        ("ANSIBLE_CALLBACK_RESULT_FORMAT", "json"), ("ANSIBLE_RETRY_FILES_ENABLED", "0"), ("ANSIBLE_ROLES_PATH", rolesPath),
    ];

    /// <summary>The script and the stdin it reads its secrets from. <paramref name="mapPath"/> turns a local path into the control node's.</summary>
    /// <exception cref="FormatException">Extra vars that aren't a mapping or name=value lines, or a vault password with a line break.</exception>
    public static (string Script, string Stdin) Build(AnsibleRunRequest r, Func<string, string> mapPath)
    {
        List<(string File, string Line)> secrets = [];
        if (!string.IsNullOrWhiteSpace(r.ExtraVars)) secrets.Add(("extra.json", ExtraVarsJson(r.ExtraVars)));
        if (!string.IsNullOrEmpty(r.BecomePassword)) secrets.Add(("become.json", JsonSerializer.Serialize(new Dictionary<string, string> { ["ansible_become_password"] = r.BecomePassword })));
        if (!string.IsNullOrEmpty(r.VaultPassword))
        {
            if (r.VaultPassword.IndexOfAny(['\n', '\r']) >= 0) throw new FormatException("A vault password can't contain a line break.");
            secrets.Add(("vault", r.VaultPassword));
        }
        if (!string.IsNullOrWhiteSpace(r.InventoryJson))
        {
            if (r.InventoryJson.IndexOfAny(['\n', '\r']) >= 0) throw new FormatException("A generated inventory is one line of JSON.");
            secrets.Add(("inventory.json", r.InventoryJson));
        }

        var sb = new StringBuilder();
        sb.Append("cd ").Append(Quote(mapPath(r.ProjectDir))).Append(" || exit 2\n");
        sb.Append("echo \"").Append(PidMarker).Append("$$\"\n");
        sb.Append("command -v ansible-playbook >/dev/null 2>&1 || { echo '").Append(MissingMarker).Append("'; exit 127; }\n");
        if (secrets.Count > 0)
        {
            sb.Append("umask 077\n");
            sb.Append("pf_d=$(mktemp -d) || exit 2\n");
            sb.Append("trap 'rm -rf \"$pf_d\"' EXIT\n");
            sb.Append("trap 'exit 130' INT TERM HUP\n");
            foreach (var (file, _) in secrets)
                sb.Append("IFS= read -r pf_l || true\nprintf '%s\\n' \"$pf_l\" > \"$pf_d/").Append(file).Append("\"\n");
            sb.Append("pf_l=\n");
        }
        foreach (var (name, value) in Environment(mapPath(Path.Combine(r.ProjectDir, "roles"))))
            sb.Append("export ").Append(name).Append('=').Append(Quote(value)).Append('\n');
        sb.Append("ansible-playbook");
        foreach (var a in Arguments(r)) sb.Append(' ').Append(Quote(a));
        foreach (var (file, _) in secrets)
            sb.Append(file switch
            {
                "vault" => " --vault-password-file \"$pf_d/vault\"",
                "inventory.json" => " -i \"$pf_d/inventory.json\"",
                _ => $" -e \"@$pf_d/{file}\"",
            });
        sb.Append('\n');
        return (sb.ToString(), string.Concat(secrets.Select(s => s.Line + "\n")));
    }

    /// <summary>ansible-playbook's arguments without the secret files (those are added by <see cref="Build"/>).</summary>
    public static IReadOnlyList<string> Arguments(AnsibleRunRequest r)
    {
        List<string> args = [r.Playbook];
        if (!string.IsNullOrWhiteSpace(r.Inventory)) args.AddRange(["-i", r.Inventory.Trim()]);
        if (!string.IsNullOrWhiteSpace(r.Limit)) args.AddRange(["--limit", r.Limit.Trim()]);
        if (!string.IsNullOrWhiteSpace(r.Tags)) args.AddRange(["--tags", r.Tags.Trim()]);
        if (!string.IsNullOrWhiteSpace(r.SkipTags)) args.AddRange(["--skip-tags", r.SkipTags.Trim()]);
        if (r.Check) args.AddRange(["--check", "--diff"]);
        if (r.Verbosity > 0) args.Add("-" + new string('v', Math.Clamp(r.Verbosity, 1, 4)));
        return args;
    }

    /// <summary>POSIX single quoting: any text, as one word.</summary>
    public static string Quote(string s) => s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or ':' or '=' or ',' or '@')
        ? s : "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>Extra variables as one line of JSON: a YAML/JSON mapping, or <c>name=value</c> lines (values as text).</summary>
    /// <exception cref="FormatException">Neither.</exception>
    public static string ExtraVarsJson(string text)
    {
        var t = text.Trim();
        YamlMappingNode? map = null;
        if (!LooksLikeAssignments(t))
        {
            try { map = AnsibleYaml.Parse(t).Root as YamlMappingNode; }
            catch (YamlException ex) { throw new FormatException($"Extra vars: {ex.Message}", ex); }
            if (map is null) throw new FormatException("Extra vars are a YAML or JSON mapping (name: value), or name=value lines.");
        }
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            if (map is not null) AnsibleYaml.WriteJson(w, map);
            else
            {
                w.WriteStartObject();
                foreach (var line in t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var eq = line.IndexOf('=');
                    w.WriteString(line[..eq].Trim(), line[(eq + 1)..].Trim());
                }
                w.WriteEndObject();
            }
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    static bool LooksLikeAssignments(string t) =>
        t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).All(l =>
        {
            int eq = l.IndexOf('='), colon = l.IndexOf(':');
            return eq > 0 && (colon < 0 || colon > eq);
        });

    /// <summary>
    /// A Windows path as WSL sees it: <c>C:\work\ws</c> → <c>/mnt/c/work/ws</c>; inside the distro's own file system
    /// (<c>\\wsl$\Ubuntu\home\me</c>, <c>\\wsl.localhost\Ubuntu\home\me</c>) → <c>/home/me</c>. Null for other paths (network shares).
    /// </summary>
    public static string? ToWslPath(string windowsPath)
    {
        var p = windowsPath.Replace('/', '\\');
        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':')
        {
            var rest = p[2..].Replace('\\', '/');
            return "/mnt/" + char.ToLowerInvariant(p[0]) + (rest.Length == 0 || rest[0] == '/' ? rest : "/" + rest);
        }
        foreach (var prefix in new[] { @"\\wsl$\", @"\\wsl.localhost\" })
        {
            if (!p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = p[prefix.Length..];
            var slash = rest.IndexOf('\\');
            return slash < 0 ? "/" : rest[slash..].Replace('\\', '/');
        }
        return null;
    }
}
