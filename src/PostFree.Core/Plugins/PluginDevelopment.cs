using System.Globalization;
using System.IO.Compression;

namespace PostFree.Core.Plugins;

/// <summary>A plugin running from a build folder for this run only. <see cref="PluginRuntime"/> writes no crash marker for it and gives it this data folder,
/// so nothing about it reaches <c>state.json</c>, or the data of an installed plugin with the same id.</summary>
/// <param name="SourceFolder">The build folder the author named.</param>
/// <param name="DataFolder">The plugin's <c>DataFolder</c> in development, kept between runs.</param>
/// <param name="ReplacesInstalledVersion">The installed version it stands in for in this run, untouched.</param>
public sealed record PluginDevelopmentInfo(string SourceFolder, string DataFolder, string? ReplacesInstalledVersion = null);

/// <summary>The one exception to "plugins load only from the installed location". The app's <c>--plugin-dev</c> flag is the only caller: this reads no settings, no state file and no
/// workspace, and writes nothing that a later run reads. The build output is copied so it stays free to rebuild, through the same pack, inspect and extract steps as an install.
/// <code>
/// root/runs/&lt;pid&gt;-&lt;start ticks&gt;-&lt;unique&gt;/&lt;id&gt;/&lt;version&gt;/  this run's copy; removed by a later start once that process has gone
/// root/data/&lt;id&gt;/                                      the plugin's data folder in development, kept
/// </code></summary>
public static class PluginDevelopment
{
    const string RunsFolder = "runs", DataFolderName = "data";

    /// <summary>The folder beside the plugins folder, so the catalog never sees it.</summary>
    public static string RootFor(string catalogRoot) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(catalogRoot)) + "-dev";

    /// <summary>Removes the copies of runs that have ended. With none it costs one existence check. A copy of a process still running stays: it may still load from it.</summary>
    public static void CleanUp(string root)
    {
        var runs = Path.Combine(root, RunsFolder);
        if (!Directory.Exists(runs)) return;
        try
        {
            foreach (var run in Directory.EnumerateDirectories(runs))
                if (!IsLive(Path.GetFileName(run)))
                    PluginCatalog.TryDelete(run);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next start.
        }
    }

    static bool IsLive(string runName)
    {
        var parts = runName.Split('-');
        return parts.Length == 3
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && PluginCatalog.IsProcessRunning(pid, ticks);
    }

    /// <summary>Copies each folder into a folder of this run and returns one entry for each: enabled, or invalid with the reasons an install would give.</summary>
    public static async Task<IReadOnlyList<PluginEntry>> LoadAsync(string root, IEnumerable<string> folders, PluginPackageLimits? limits = null, CancellationToken ct = default)
    {
        var run = Path.Combine(root, RunsFolder, $"{Environment.ProcessId}-{PluginCatalog.CurrentProcessStartTicks()}-{Guid.NewGuid():N}");
        List<PluginEntry> entries = [];
        foreach (var folder in folders.Select(f => string.IsNullOrWhiteSpace(f) ? "" : Path.GetFullPath(f)).Distinct())
            entries.Add(await LoadOneAsync(root, run, folder, entries, limits ?? new(), ct).ConfigureAwait(false));
        return entries;
    }

    static async Task<PluginEntry> LoadOneAsync(string root, string run, string source, List<PluginEntry> earlier, PluginPackageLimits limits, CancellationToken ct)
    {
        if (source.Length == 0) return Invalid("--plugin-dev", "", null, ["--plugin-dev needs a folder after it."]);
        var package = Path.Combine(run, Guid.NewGuid().ToString("N") + PluginPackage.Extension);
        try
        {
            // No compression: the package only lives until it has been extracted a few lines down.
            var audit = await PluginAudit.RunOnFolderAsync(source, package, CompressionLevel.NoCompression, limits, ct).ConfigureAwait(false);
            var inspection = audit.Inspection;
            // One plugin per id in a run. The path can't be anyone's id, so the second folder still gets its own row.
            if (inspection.Manifest is { } declared && earlier.FirstOrDefault(e => e.Id == declared.Id) is { } first)
                return Invalid(source, source, declared, [$"id: {declared.Id} is already loaded from {first.Development?.SourceFolder}."]);
            if (inspection is not { IsValid: true, Manifest: { } manifest })
                return Invalid(inspection.Manifest?.Id ?? source, source, inspection.Manifest, [.. inspection.Errors.Select(e => e.ToString())]);

            var target = Path.Combine(run, manifest.Id, manifest.Version);
            Directory.CreateDirectory(target);
            using (var zip = PluginPackage.Open(package, limits, out _)!) PluginPackage.Extract(zip, target, limits, ct);
            return new()
            {
                Id = manifest.Id,
                State = PluginState.Enabled,
                Version = manifest.Version,
                Directory = target,
                Manifest = manifest,
                Errors = audit.Warnings,
                Development = new(source, Path.Combine(root, DataFolderName, manifest.Id)),
            };
        }
        catch (Exception ex) when (PluginPackage.IsBadPackage(ex))
        {
            return Invalid(source, source, null, ["Cannot copy the folder: " + ex.Message]);
        }
        finally
        {
            // A scanner may hold it for a moment. If so, it goes with the rest of this run's folder at a later start.
            try { File.Delete(package); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    static PluginEntry Invalid(string id, string source, PluginManifest? manifest, IReadOnlyList<string> errors) => new()
    {
        Id = id,
        State = PluginState.Invalid,
        Version = manifest?.Version,
        Manifest = manifest,
        Errors = errors,
        Development = new(source, ""),
    };

    /// <summary>The run's plugins with these in place of installed ones of the same id, which stay as they are on disk. Same report otherwise.</summary>
    public static PluginStartupReport Apply(PluginStartupReport startup, IReadOnlyList<PluginEntry> development) => startup with
    {
        Entries =
        [
            .. startup.Entries.Where(e => development.All(d => d.Id != e.Id)),
            .. development.Select(d => startup.Entries.FirstOrDefault(e => e.Id == d.Id) is { Version: { } installed }
                ? d with { Development = d.Development! with { ReplacesInstalledVersion = installed } }
                : d),
        ],
    };
}
