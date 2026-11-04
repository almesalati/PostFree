using System.IO.Compression;
using System.Text;
using YamlDotNet.Core;

namespace PostFree.Core.Ansible;

/// <summary>
/// "Export": a playbook with what it needs to run anywhere with plain ansible-playbook: the playbook (and playbooks it imports), the
/// roles it names, the inventories, the vars and task files it references, the shared group_vars/, host_vars/, files/, templates/
/// and library/ folders, and an ansible.cfg pointing at them. As a folder or a zip.
/// </summary>
// NOTE: role dependencies from meta/main.yml and files reached only through Jinja (src: "{{ item }}") aren't followed; the shared
// folders and whole role folders usually cover them.
public static class AnsibleExport
{
    static readonly string[] SharedDirs = ["group_vars", "host_vars", "files", "templates", "library", "filter_plugins", "module_utils", "collections"];

    /// <summary>What the export holds: path inside it ('/' separated) → full source path. ansible.cfg is not in it (see <see cref="Config"/>).</summary>
    public static SortedDictionary<string, string> Collect(string projectDir, string playbook)
    {
        SortedDictionary<string, string> files = new(StringComparer.Ordinal);
        HashSet<string> roles = new(StringComparer.Ordinal);
        Queue<string> books = new([playbook]);
        while (books.TryDequeue(out var rel))
        {
            var full = Path.Combine(projectDir, rel);
            if (!File.Exists(full) || !files.TryAdd(rel, full)) continue;
            AnsiblePlaybook book;
            try { book = AnsiblePlaybook.Parse(File.ReadAllText(full)); }
            catch (Exception ex) when (ex is YamlException or InvalidDataException) { continue; }
            var dir = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
            foreach (var play in book.Plays)
            {
                if (play.ImportPlaybook is { } imported) books.Enqueue(Join(dir, imported));
                roles.UnionWith(play.RoleNames);
                foreach (var f in play.VarsFiles) AddFile(Join(dir, f));
                foreach (var t in play.AllTasks()) Referenced(t, dir);
            }
        }
        foreach (var role in roles)
            AddDir($"roles/{role}");
        AddDir("inventory");
        foreach (var d in SharedDirs) AddDir(d);
        if (File.Exists(Path.Combine(projectDir, "requirements.yml"))) AddFile("requirements.yml");
        return files;

        void Referenced(AnsibleTask t, string dir)
        {
            var schema = ModuleCatalog.Find(t.Module);
            switch (schema?.Name)
            {
                case "ansible.builtin.include_role" or "ansible.builtin.import_role" when AnsibleYaml.Scalar(t.GetArg("name")) is { } r && !r.Contains("{{", StringComparison.Ordinal):
                    roles.Add(r);
                    break;
                case "ansible.builtin.include_tasks" or "ansible.builtin.import_tasks" or "ansible.builtin.include_vars"
                    when AnsibleYaml.Scalar(t.GetArg("file", schema.FreeForm)) is { } f:
                    AddFile(Join(dir, f));
                    break;
            }
        }

        void AddFile(string rel)
        {
            if (rel.Contains("{{", StringComparison.Ordinal) || Path.IsPathRooted(rel) || rel.Split('/').Contains("..")) return;
            var full = Path.Combine(projectDir, rel);
            if (File.Exists(full)) files.TryAdd(rel, full);
        }

        void AddDir(string rel)
        {
            var full = Path.Combine(projectDir, rel);
            if (!Directory.Exists(full)) return;
            foreach (var f in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                files.TryAdd(Path.GetRelativePath(projectDir, f).Replace('\\', '/'), f);
        }
    }

    static string Join(string dir, string rel) => (dir.Length == 0 ? rel : dir + "/" + rel).Replace('\\', '/');

    /// <summary>The export's ansible.cfg: roles and the inventory next to it (the project's own ansible.cfg wins when it has one).</summary>
    public static string Config(string? inventory) =>
        "[defaults]\nroles_path = ./roles\n" + (inventory is { Length: > 0 } ? $"inventory = ./{inventory}\n" : "") + "retry_files_enabled = False\n";

    public static void ToZip(string projectDir, string playbook, string? inventory, string zipPath)
    {
        var tmp = zipPath + ".tmp";
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
            foreach (var (name, bytes) in Entries(projectDir, playbook, inventory))
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var s = entry.Open();
                s.Write(bytes);
            }
        File.Move(tmp, zipPath, overwrite: true);
    }

    public static void ToFolder(string projectDir, string playbook, string? inventory, string folder)
    {
        foreach (var (name, bytes) in Entries(projectDir, playbook, inventory))
        {
            var target = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
        }
    }

    static IEnumerable<(string Name, byte[] Bytes)> Entries(string projectDir, string playbook, string? inventory)
    {
        var cfg = Path.Combine(projectDir, "ansible.cfg");
        yield return ("ansible.cfg", File.Exists(cfg) ? File.ReadAllBytes(cfg) : Encoding.UTF8.GetBytes(Config(inventory)));
        foreach (var (name, source) in Collect(projectDir, playbook)) yield return (name, File.ReadAllBytes(source));
    }
}
