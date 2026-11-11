using System.Text;
using PostFree.Core.Ansible;

namespace PostFree.Core.Storage;

/// <summary><see cref="PlaybookFolder"/>: a folder of playbooks (<c>web/</c>, <c>web/prod/</c>), listed even when empty.</summary>
public enum AnsibleFileKind { Playbook, Inventory, Role, PlaybookFolder }

/// <summary>
/// A playbook (<c>site.yml</c>, <c>web/deploy.yml</c>), an inventory (<c>inventory/prod.yml</c>), a role (<c>roles/web</c>) or a
/// playbook folder (<c>web</c>), by its path under ansible/.
/// </summary>
public sealed record AnsibleFile(string Path, AnsibleFileKind Kind)
{
    public string Name => Kind is AnsibleFileKind.Role or AnsibleFileKind.PlaybookFolder ? Path[(Path.LastIndexOf('/') + 1)..]
        : System.IO.Path.GetFileNameWithoutExtension(Path[(Path.LastIndexOf('/') + 1)..]);

    /// <summary>The folder it is in under ansible/ ("web/prod"), "" at the top.</summary>
    public string Folder => Path.LastIndexOf('/') is var i and > 0 ? Path[..i] : "";
}

/// <summary>
/// The Ansible project under ansible/, as plain Ansible files that work with ansible-playbook as they are: playbooks
/// (<c>ansible/*.yml</c>), YAML inventories (<c>ansible/inventory/*.yml</c>) and roles (<c>ansible/roles/&lt;name&gt;/tasks/main.yml</c>,
/// handlers, defaults, vars, templates/, files/). The text is the model's deterministic YAML (Ansible/AnsibleYaml.cs): LF line
/// endings, UTF-8 without a BOM, atomic writes, unchanged bytes skipped, <see cref="Mutated"/> raised for realtime. A path given here
/// is relative to ansible/ and may not leave it.
/// </summary>
public sealed partial class WorkspaceStore
{
    public const string AnsibleDir = "ansible", AnsibleInventoryDir = "inventory", AnsibleRolesDir = "roles";

    /// <summary>Top-level YAML files that aren't playbooks.</summary>
    static readonly HashSet<string> AnsibleNotPlaybooks = new(StringComparer.OrdinalIgnoreCase) { "requirements.yml", "requirements.yaml", "galaxy.yml", ".ansible-lint.yml" };

    /// <summary>Folders of Ansible's own layout (vars, roles, plugins…): never playbook folders, at any depth.</summary>
    static readonly HashSet<string> AnsibleReservedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        AnsibleInventoryDir, AnsibleRolesDir, "group_vars", "host_vars", "vars", "defaults", "tasks", "handlers", "meta", "files", "templates",
        "collections", "library", "module_utils", "plugins", "filter_plugins", "lookup_plugins", "callback_plugins", "action_plugins",
        "molecule", "tests", "venv", ".venv", "node_modules",
    };

    public string AnsiblePath => System.IO.Path.Combine(Root, AnsibleDir);

    /// <summary>Is <paramref name="fullPath"/> (a file or folder) inside ansible/?</summary>
    public bool IsAnsiblePath(string fullPath)
    {
        var rel = System.IO.Path.GetRelativePath(AnsiblePath, fullPath);
        return rel != "." && rel != ".." && !rel.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(rel);
    }

    public static bool IsYamlFile(string name) =>
        name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The playbooks (and their folders), inventories and roles, each kind by name. Playbooks sit at the top of ansible/ or in folders
    /// below it (not Ansible's own: <see cref="AnsibleReservedDirs"/>); in a folder only YAML that is a list (of plays) counts, so a
    /// vars file there isn't taken for one. Runs find roles/ through ANSIBLE_ROLES_PATH (<see cref="Ansible.AnsibleCommandLine"/>),
    /// so a playbook in a folder uses the same roles as one at the top.
    /// </summary>
    // NOTE: group_vars/ and host_vars/ beside a playbook load only beside that playbook (Ansible's rule): a playbook in a folder
    // doesn't see the top level's. Keep those next to the inventory (inventory/group_vars/), which every playbook sees.
    public IReadOnlyList<AnsibleFile> LoadAnsible()
    {
        List<AnsibleFile> files = [];
        if (!Directory.Exists(AnsiblePath)) return files;
        foreach (var f in Names(Directory.EnumerateFiles(AnsiblePath)).Where(n => IsYamlFile(n) && !AnsibleNotPlaybooks.Contains(n)))
            files.Add(new(f, AnsibleFileKind.Playbook));
        void Folder(string dir, string rel)
        {
            files.Add(new(rel, AnsibleFileKind.PlaybookFolder));
            foreach (var f in Names(Directory.EnumerateFiles(dir)).Where(n => IsYamlFile(n) && IsPlaybookText(System.IO.Path.Combine(dir, n))))
                files.Add(new($"{rel}/{f}", AnsibleFileKind.Playbook));
            foreach (var d in Names(Directory.EnumerateDirectories(dir)).Where(d => !AnsibleReservedDirs.Contains(d)))
                Folder(System.IO.Path.Combine(dir, d), $"{rel}/{d}");
        }
        foreach (var d in Names(Directory.EnumerateDirectories(AnsiblePath)).Where(d => !AnsibleReservedDirs.Contains(d)))
            Folder(System.IO.Path.Combine(AnsiblePath, d), d);
        var inventory = System.IO.Path.Combine(AnsiblePath, AnsibleInventoryDir);
        if (Directory.Exists(inventory))
            foreach (var f in Names(Directory.EnumerateFiles(inventory)).Where(IsYamlFile))
                files.Add(new($"{AnsibleInventoryDir}/{f}", AnsibleFileKind.Inventory));
        var roles = System.IO.Path.Combine(AnsiblePath, AnsibleRolesDir);
        if (Directory.Exists(roles))
            foreach (var d in Names(Directory.EnumerateDirectories(roles)))
                files.Add(new($"{AnsibleRolesDir}/{d}", AnsibleFileKind.Role));
        return files;

        static IEnumerable<string> Names(IEnumerable<string> paths) =>
            paths.Select(System.IO.Path.GetFileName).OfType<string>().Where(n => n.Length > 0 && n[0] != '.').Order(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether a YAML file looks like a playbook: its first content line (after comments and <c>---</c>) starts a list.</summary>
    static bool IsPlaybookText(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            for (var n = 0; n < 200 && reader.ReadLine() is { } line; n++)
            {
                var t = line.Trim();
                if (t.Length == 0 || t[0] == '#' || t.StartsWith("---", StringComparison.Ordinal)) continue;
                return t[0] == '-';
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>The full path of <paramref name="relativePath"/> under ansible/. Throws <see cref="ArgumentException"/> for an empty
    /// path, a rooted one, or one that leaves ansible/.</summary>
    public string AnsibleFullPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || System.IO.Path.IsPathRooted(relativePath))
            throw new ArgumentException($"'{relativePath}' isn't a path in ansible/", nameof(relativePath));
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(AnsiblePath, relativePath));
        if (!IsAnsiblePath(full)) throw new ArgumentException($"'{relativePath}' is outside ansible/", nameof(relativePath));
        return full;
    }

    /// <summary>The path under ansible/ of a full path inside it, '/' separated.</summary>
    public string AnsibleRelativePath(string fullPath) => System.IO.Path.GetRelativePath(AnsiblePath, fullPath).Replace('\\', '/');

    public bool AnsibleExists(string relativePath) => File.Exists(AnsibleFullPath(relativePath)) || Directory.Exists(AnsibleFullPath(relativePath));

    public string ReadAnsible(string relativePath) => File.ReadAllText(AnsibleFullPath(relativePath));

    /// <summary>Writes a file under ansible/ (folders made as needed): LF line endings, UTF-8 without a BOM, skipped when unchanged.</summary>
    public void SaveAnsible(string relativePath, string text)
    {
        var path = AnsibleFullPath(relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        if (WriteAtomic(path, new UTF8Encoding(false).GetBytes(text.ReplaceLineEndings("\n")))) Mutated?.Invoke(StoreMutation.Written, path, null);
    }

    /// <summary>Makes a folder under ansible/ (a playbook folder); nothing to commit until a file is in it (git keeps folders with their files).</summary>
    public void CreateAnsibleFolder(string relativePath) => Directory.CreateDirectory(AnsibleFullPath(relativePath));

    /// <summary>Whether <paramref name="name"/> is one of Ansible's own folder names (roles, group_vars…), never a playbook folder.</summary>
    public static bool IsReservedAnsibleDir(string name) => AnsibleReservedDirs.Contains(name);

    /// <summary>Renames or moves a file or folder within ansible/. Refuses to overwrite.</summary>
    public void MoveAnsible(string from, string to)
    {
        var (source, target) = (AnsibleFullPath(from), AnsibleFullPath(to));
        if (string.Equals(source, target, StringComparison.Ordinal)) return;
        if (!string.Equals(source, target, StringComparison.OrdinalIgnoreCase) && (File.Exists(target) || Directory.Exists(target)))
            throw new IOException($"ansible/{to} already exists");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
        if (Directory.Exists(source)) MoveDirectory(source, target);
        else File.Move(source, target);
        Mutated?.Invoke(StoreMutation.Moved, target, source);
    }

    /// <summary>Deletes a file, or a folder (a role) with everything in it.</summary>
    public void DeleteAnsible(string relativePath)
    {
        var path = AnsibleFullPath(relativePath);
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
        else return;
        Mutated?.Invoke(StoreMutation.Deleted, path, null);
    }

    /// <summary>Reads a role: its tasks, handlers, defaults and vars (missing files are empty) and the names of its templates and files.</summary>
    /// <exception cref="YamlDotNet.Core.YamlException">A file isn't YAML.</exception>
    /// <exception cref="InvalidDataException">A file is YAML of the wrong shape.</exception>
    public AnsibleRole LoadRole(string name)
    {
        var dir = $"{AnsibleRolesDir}/{name}";
        var role = new AnsibleRole(name);
        string? Text(string file) => File.Exists(AnsibleFullPath($"{dir}/{file}")) ? ReadAnsible($"{dir}/{file}") : null;
        if (Text(AnsibleRole.TasksFile) is { } tasks) { var (t, h) = AnsibleTaskFile.Parse(tasks); role.Tasks.AddRange(t); role.Headers[AnsibleRole.TasksFile] = h; }
        if (Text(AnsibleRole.HandlersFile) is { } handlers) { var (t, h) = AnsibleTaskFile.Parse(handlers); role.Handlers.AddRange(t); role.Headers[AnsibleRole.HandlersFile] = h; }
        if (Text(AnsibleRole.DefaultsFile) is { } defaults) { var (v, h) = AnsibleVarsFile.Parse(defaults); role.Defaults = v; role.Headers[AnsibleRole.DefaultsFile] = h; }
        if (Text(AnsibleRole.VarsFile) is { } vars) { var (v, h) = AnsibleVarsFile.Parse(vars); role.Vars = v; role.Headers[AnsibleRole.VarsFile] = h; }
        role.Templates.AddRange(RoleFiles(name, "templates"));
        role.Files.AddRange(RoleFiles(name, "files"));
        return role;
    }

    /// <summary>Files under a role's templates/ or files/ ('/' separated, relative to that folder), by name.</summary>
    public IReadOnlyList<string> RoleFiles(string role, string folder)
    {
        var dir = AnsibleFullPath($"{AnsibleRolesDir}/{role}/{folder}");
        if (!Directory.Exists(dir)) return [];
        return [.. Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(f => System.IO.Path.GetRelativePath(dir, f).Replace('\\', '/'))
            .Where(f => f[0] != '.').Order(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Writes a role's YAML files (tasks, handlers, defaults, vars: each that has content or a file already).</summary>
    public void SaveRole(AnsibleRole role)
    {
        var dir = $"{AnsibleRolesDir}/{role.Name}";
        Directory.CreateDirectory(AnsibleFullPath(dir));
        foreach (var (path, text) in role.Render(p => File.Exists(AnsibleFullPath($"{dir}/{p}")))) SaveAnsible($"{dir}/{path}", text);
    }
}
