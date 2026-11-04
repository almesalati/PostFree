using System.Text;
using PostFree.Core.Ansible;

namespace PostFree.Core.Storage;

public enum AnsibleFileKind { Playbook, Inventory, Role }

/// <summary>A playbook (<c>site.yml</c>), an inventory (<c>inventory/prod.yml</c>) or a role (<c>roles/web</c>), by its path under ansible/.</summary>
public sealed record AnsibleFile(string Path, AnsibleFileKind Kind)
{
    public string Name => Kind == AnsibleFileKind.Role ? Path[(Path.LastIndexOf('/') + 1)..] : System.IO.Path.GetFileNameWithoutExtension(Path[(Path.LastIndexOf('/') + 1)..]);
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

    public string AnsiblePath => System.IO.Path.Combine(Root, AnsibleDir);

    /// <summary>Is <paramref name="fullPath"/> (a file or folder) inside ansible/?</summary>
    public bool IsAnsiblePath(string fullPath)
    {
        var rel = System.IO.Path.GetRelativePath(AnsiblePath, fullPath);
        return rel != "." && rel != ".." && !rel.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(rel);
    }

    public static bool IsYamlFile(string name) =>
        name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase);

    /// <summary>The playbooks, inventories and roles, each kind by name.</summary>
    // NOTE: playbooks are the top level of ansible/ only (where Ansible finds roles/ beside them); playbooks in subfolders would
    // need a roles path per folder.
    public IReadOnlyList<AnsibleFile> LoadAnsible()
    {
        List<AnsibleFile> files = [];
        if (!Directory.Exists(AnsiblePath)) return files;
        foreach (var f in Names(Directory.EnumerateFiles(AnsiblePath)).Where(n => IsYamlFile(n) && !AnsibleNotPlaybooks.Contains(n)))
            files.Add(new(f, AnsibleFileKind.Playbook));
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
