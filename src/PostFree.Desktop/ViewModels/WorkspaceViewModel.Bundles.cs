using System.IO;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// PostFree bundles (<see cref="WorkspaceStore.WriteBundle"/>): items of any pane, or the whole workspace, as a zip of their files
/// for another workspace; imported by id (File > Import… takes them).
/// </summary>
public sealed partial class WorkspaceViewModel
{
    const string BundleFilter = "PostFree bundle (*.zip)|*.zip";

    /// <summary>
    /// Asks where to save (the folder exported to last) and writes a bundle of <paramref name="paths"/> (files or folders) with the
    /// folder and group files above them, so an import puts them back in their folders; a toast says where it went.
    /// </summary>
    public async Task ExportBundleAsync(string name, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        var settings = AppSettings.Current;
        if (await Ui.PickSaveFileAsync("Export as a PostFree bundle", name + ".postfree.zip", BundleFilter, settings?.ExportFolder) is not { } zip) return;
        var all = paths.Concat(paths.SelectMany(ContainersAbove)).Distinct(StringComparer.Ordinal).ToList();
        try
        {
            var count = await Task.Run(() =>
            {
                var temp = zip + ".tmp";
                int n;
                using (var file = File.Create(temp)) n = Store.WriteBundle(all, file);
                File.Move(temp, zip, overwrite: true);
                return n;
            });
            var dir = Path.GetDirectoryName(zip)!;
            if (settings is not null)
            {
                settings.ExportFolder = dir;
                settings.Save();
            }
            Ui.Notify($"Exported {name}", $"{count} file{(count == 1 ? "" : "s")} in {Path.GetFileName(zip)}. Click to show the folder.", UiNotice.Success,
                () => _ = Ui.OpenFolderAsync(dir));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await Ui.AlertAsync("Export failed", ex.Message);
        }
    }

    /// <summary>The folder.json / group.json files of the folders above <paramref name="path"/> in its pane (they place it on import).</summary>
    IEnumerable<string> ContainersAbove(string path)
    {
        var root = Path.GetFullPath(Workspace.Root);
        for (var dir = Path.GetDirectoryName(Path.GetFullPath(path)); dir is not null && dir.Length > root.Length; dir = Path.GetDirectoryName(dir))
            foreach (var marker in (string[])[WorkspaceStore.FolderFile, WorkspaceStore.GroupFile])
                if (File.Exists(Path.Combine(dir, marker))) yield return Path.Combine(dir, marker);
    }

    /// <summary>A collection, folder or request as a bundle, with the workspace's environments (their files hold no secrets).</summary>
    public Task ExportItemBundleAsync(TreeItem item) => ExportBundleAsync(item.Name, [item.Path, Path.Combine(Workspace.Root, "environments")]);

    /// <summary>Everything shareable in the workspace (collections, environments, monitors, databases, brokers, Proxmox connections, hosts, scripts, Ansible).</summary>
    public Task ExportWorkspaceBundleAsync() => ExportBundleAsync(Name,
        [.. new[] { "collections", "environments", "monitors", WorkspaceStore.DatabasesDir, WorkspaceStore.BrokersDir, WorkspaceStore.ProxmoxDir, WorkspaceStore.HostsDir,
            WorkspaceStore.ScriptsDir, WorkspaceStore.AnsibleDir }.Select(d => Path.Combine(Workspace.Root, d)).Where(Directory.Exists)]);

    /// <summary>
    /// Imports a bundle: asks whether items already here (same id) keep this workspace's version or take the bundle's, writes the
    /// files, then re-reads what changed as a pull does.
    /// </summary>
    public async Task ImportBundleAsync(string zip)
    {
        var name = Path.GetFileName(zip);
        if (await Ui.ChooseAsync("Import bundle", $"Import {name}? Items that aren't here yet are added. Items you already have (the same id): keep yours, or replace them with the bundle's?",
                "Keep mine", "Replace") is not { } keep) return;
        BundleImportResult result;
        try
        {
            result = await Task.Run(() =>
            {
                using var file = File.OpenRead(zip);
                return Store.ImportBundle(file, replace: !keep);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            await Ui.AlertAsync("Import failed", ex.Message);
            return;
        }
        if (result.Written.Count > 0)
        {
            await ReloadFromDiskAsync(changed: result.Written);
            Changed($"Import bundle {name}");
        }
        Ui.Notify($"Imported {name}", $"{result.Added} added, {result.Replaced} replaced, {result.Skipped} kept as they were.", UiNotice.Success);
    }
}
