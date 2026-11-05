using System.Diagnostics;
using System.Text.Json;
using PostFree.Plugins;

namespace PostFree.Core.Plugins;

public enum PluginState { Enabled, Disabled, Incompatible, Invalid, Faulted, PendingInstall, PendingUninstall }

/// <summary>One plugin folder as the catalog sees it, from its manifest and the state file. No assembly was loaded to produce this.</summary>
public sealed record PluginEntry
{
    public required string Id { get; init; }
    public required PluginState State { get; init; }
    /// <summary>The version in <see cref="Directory"/>: the active one, or for a first install the pending one. Null when none could be read.</summary>
    public string? Version { get; init; }
    /// <summary>The pending update or first install, if any.</summary>
    public string? PendingVersion { get; init; }
    public string? Directory { get; init; }
    public PluginManifest? Manifest { get; init; }
    /// <summary>Why the plugin is invalid, plus any contributions it declared but did not register once activated.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];
    /// <summary>Why the plugin is faulted.</summary>
    public string? Fault { get; init; }
    /// <summary>A pending uninstall also deletes the plugin's data folder.</summary>
    public bool DeletesData { get; init; }
    /// <summary>Set when this run loaded the plugin from a build folder rather than the installed location.</summary>
    public PluginDevelopmentInfo? Development { get; init; }
}

/// <summary>The result of <see cref="PluginCatalog.StartupAsync"/>. Hand it to <see cref="PluginRuntime"/>; it describes this run of the app.</summary>
public sealed record PluginStartupReport
{
    public IReadOnlyList<PluginEntry> Entries { get; init; } = [];
    /// <summary>The <c>--no-plugins</c> mode: the list is real, so plugins can be managed, but none can activate.</summary>
    public bool SafeMode { get; init; }
    /// <summary>Plugins found mid-activation from a run that ended: disabled now, with the reason in <see cref="PluginEntry.Fault"/>.</summary>
    public IReadOnlyList<string> CrashedPlugins { get; init; } = [];
    /// <summary>Pending operations that could not be applied; they are retried at the next start.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];
}

internal sealed class PluginStateFile
{
    public Dictionary<string, PluginStateRecord> Plugins { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class PluginStateRecord
{
    public bool Enabled { get; set; }
    public string? ActiveVersion { get; set; }
    public string? PendingVersion { get; set; }
    public bool PendingUninstall { get; set; }
    /// <summary>Read only with <see cref="PendingUninstall"/>: the uninstall also deletes the plugin's data folder.</summary>
    public bool DeleteData { get; set; }
    public string? Fault { get; set; }
    /// <summary>The crash guard: set by the process that is activating this plugin.</summary>
    public int? ActivatingPid { get; set; }
    public long? ActivatingProcessStartTicks { get; set; }
}

/// <summary>Installed plugins under a user-scope root the app passes in. It is the only place plugins are found: never a workspace, because a workspace
/// is a git repo and loading from one would run a teammate's code on clone. It reads manifests only and does nothing until called, so a host
/// that never calls it (the server) pays nothing.
/// <code>
/// root/state.json            enabled state, pending operations, crash bookkeeping
/// root/&lt;id&gt;/&lt;version&gt;/       an installed plugin
/// root/.data/&lt;id&gt;/           the plugin's private data, kept across updates, and across an uninstall unless asked otherwise
/// root/.staging/             temp folders for installs and folders on their way out, emptied at startup
/// </code></summary>
public sealed class PluginCatalog(string root, PluginPackageLimits? limits = null)
{
    const string StateFileName = "state.json", StagingFolder = ".staging", DataFolderName = ".data";

    readonly PluginPackageLimits _limits = limits ?? new();
    readonly Lock _gate = new();
    long? _processStartTicks;

    public string Root { get; } = Path.GetFullPath(root);

    /// <summary>The plugin's private data folder. Not created here.</summary>
    public string DataFolder(string id) => Path.Combine(Root, DataFolderName, id);

    /// <summary>Call once at app start, before any plugin loads: applies pending uninstalls and updates, disables plugins that crashed the
    /// last run during activation, and scans. Runs off the caller's thread. With no plugins folder it costs one existence check.
    /// Pending operations apply in safe mode too: they only touch files, and an uninstall may be how the user gets out of trouble.</summary>
    public Task<PluginStartupReport> StartupAsync(bool safeMode = false, CancellationToken ct = default) => Task.Run(() =>
    {
        if (!Directory.Exists(Root)) return new PluginStartupReport { SafeMode = safeMode };
        List<string> crashed = [], problems = [];
        EmptyStaging();
        lock (_gate)
        {
            var state = LoadState();
            var changed = false;
            foreach (var (id, record) in state.Plugins.ToList())
                changed |= ApplyPending(state, id, record, crashed, problems);
            if (changed) SaveState(state);
        }
        return new PluginStartupReport { Entries = Scan(ct), SafeMode = safeMode, CrashedPlugins = crashed, Problems = problems };
    }, ct);

    /// <summary>The current view, including what will change at the next start. Changes nothing.</summary>
    public Task<IReadOnlyList<PluginEntry>> ScanAsync(CancellationToken ct = default) => Task.Run(() => Scan(ct), ct);

    /// <summary>Validates the package and unpacks it into place through a temp folder and a rename, so a failure leaves what is installed untouched.
    /// It takes effect at the next start; a first install is enabled, an update keeps the enabled state. Check <see cref="PluginInspection.IsValid"/>:
    /// a bad package is reported there and does not throw.</summary>
    public Task<PluginInspection> InstallAsync(string packagePath, CancellationToken ct = default) => Task.Run(() =>
    {
        try
        {
            using var zip = PluginPackage.Open(packagePath, _limits, out var problem);
            if (zip is null) return PluginPackage.Failed(problem!);
            var inspection = PluginPackage.Inspect(zip, _limits);
            if (inspection is not { IsValid: true, Manifest: { } manifest }) return inspection;
            if (PluginApiCompatibility.Problem(manifest.ApiVersion) is { } refused) return inspection with { Errors = [refused] };

            var staging = Path.Combine(Root, StagingFolder, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                PluginPackage.Extract(zip, staging, _limits, ct);
                lock (_gate)
                {
                    var state = LoadState();
                    state.Plugins.TryGetValue(manifest.Id, out var record);
                    var final = Path.Combine(Root, manifest.Id, manifest.Version);
                    if (record is { PendingUninstall: true })
                        return inspection with { Errors = [new("id", $"{manifest.Id} is being uninstalled. Restart the app, then install it again.")] };
                    // NOTE: a loaded version's folder cannot be replaced on Windows, so reinstalling the same version is refused; staging it beside the
                    // active folder and swapping at the next start would allow it, for plugin authors iterating without bumping the version.
                    if (record?.PendingVersion == manifest.Version || (record?.ActiveVersion == manifest.Version && Directory.Exists(final)))
                        return inspection with { Errors = [new("version", $"{manifest.Id} {manifest.Version} is already installed.")] };

                    // A folder here that the state does not point to is left from an interrupted install.
                    if (Directory.Exists(final)) Directory.Delete(final, recursive: true);
                    Directory.CreateDirectory(Path.GetDirectoryName(final)!);
                    Directory.Move(staging, final);

                    record ??= new() { Enabled = true };
                    record.PendingVersion = manifest.Version;
                    state.Plugins[manifest.Id] = record;
                    SaveState(state);
                }
                return inspection;
            }
            finally
            {
                TryDelete(staging);
            }
        }
        catch (Exception ex) when (PluginPackage.IsBadPackage(ex))
        {
            return PluginPackage.Failed("Cannot install the package: " + ex.Message);
        }
    }, ct);

    /// <summary>Removes the plugin at the next start (its DLLs may be loaded and locked now). Its data folder stays, so a reinstall finds its settings.</summary>
    public Task UninstallAsync(string id, CancellationToken ct = default) => UninstallAsync(id, deleteData: false, ct);

    /// <summary>Removes the plugin at the next start and, with <paramref name="deleteData"/>, its data folder too. Both wait for that start, before any plugin loads, because a running plugin may hold its data open.</summary>
    public Task UninstallAsync(string id, bool deleteData, CancellationToken ct = default) => Task.Run(() => Mutate(id, record =>
    {
        record.PendingUninstall = true;
        record.DeleteData = deleteData;
    }), ct);

    /// <summary>Takes back a pending uninstall, and the data deletion with it.</summary>
    public Task CancelUninstallAsync(string id, CancellationToken ct = default) => Task.Run(() => Mutate(id, record =>
    {
        record.PendingUninstall = false;
        record.DeleteData = false;
    }), ct);

    /// <summary>Takes effect at the next start. Either way a recorded fault is cleared: enabling is how the user retries after a crash.</summary>
    public Task SetEnabledAsync(string id, bool enabled, CancellationToken ct = default) => Task.Run(() => Mutate(id, record =>
    {
        record.Enabled = enabled;
        record.Fault = null;
    }), ct);

    /// <summary>The crash guard's marker. Written before any plugin code runs, and still there if this process dies.</summary>
    internal void MarkActivating(string id) => Mutate(id, record =>
    {
        record.ActivatingPid = Environment.ProcessId;
        record.ActivatingProcessStartTicks = _processStartTicks ??= CurrentProcessStartTicks();
    });

    internal void ClearActivating(string id) => Mutate(id, record =>
    {
        record.ActivatingPid = null;
        record.ActivatingProcessStartTicks = null;
    });

    void Mutate(string id, Action<PluginStateRecord> change)
    {
        if (!PluginManifestValidator.IsValidId(id)) throw new ArgumentException($"'{id}' is not a plugin id.", nameof(id));
        lock (_gate)
        {
            var state = LoadState();
            if (!state.Plugins.TryGetValue(id, out var record)) state.Plugins[id] = record = new();
            change(record);
            SaveState(state);
        }
    }

    /// <summary>Applies what is pending for one plugin; true when the state changed.</summary>
    bool ApplyPending(PluginStateFile state, string id, PluginStateRecord record, List<string> crashed, List<string> problems)
    {
        var folder = Path.Combine(Root, id);
        if (record.PendingUninstall)
        {
            if (Directory.Exists(folder) && !TryRetire(folder, out var why))
            {
                problems.Add($"Cannot uninstall {id} yet: {why}");
                return false;
            }
            // The id was validated when the state file was read, so this is a folder directly under .data. The plugin goes first: a data folder that won't
            // move keeps the record, and with it the deletion, for the next start, while the plugin is already gone. A link moves as a link: its target is not touched.
            var data = DataFolder(id);
            if (record.DeleteData && Directory.Exists(data) && !TryRetire(data, out why))
            {
                problems.Add($"Cannot delete the data of {id} yet: {why}");
                return false;
            }
            state.Plugins.Remove(id);
            return true;
        }

        var changed = false;
        // Several instances can run at once: the marker of a live process is an activation in progress, not a crash.
        if (record.ActivatingPid is { } pid && !IsProcessRunning(pid, record.ActivatingProcessStartTicks))
        {
            record.ActivatingPid = null;
            record.ActivatingProcessStartTicks = null;
            record.Enabled = false;
            record.Fault = "The app stopped while this plugin was activating, so it was disabled. Enable it to try again.";
            crashed.Add(id);
            changed = true;
        }

        if (record.PendingVersion is { } pending)
        {
            if (Directory.Exists(Path.Combine(folder, pending)))
            {
                record.ActiveVersion = pending;
                record.Fault = null;
            }
            else problems.Add($"The pending version {pending} of {id} is missing, so it was dropped.");
            record.PendingVersion = null;
            changed = true;
        }

        // Old versions go best effort: another instance may hold them, and they are simply tried again at the next start.
        if (record.ActiveVersion is { } active && Directory.Exists(folder))
            foreach (var version in Directory.EnumerateDirectories(folder))
                if (!Path.GetFileName(version).Equals(active, StringComparison.Ordinal))
                    TryRetire(version, out _);
        return changed;
    }

    IReadOnlyList<PluginEntry> Scan(CancellationToken ct)
    {
        var rootInfo = new DirectoryInfo(Root);
        if (!rootInfo.Exists) return [];
        PluginStateFile state;
        lock (_gate) state = LoadState();
        List<PluginEntry> entries = [];
        foreach (var folder in rootInfo.EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            if (folder.Name.StartsWith('.')) continue;
            state.Plugins.TryGetValue(folder.Name, out var record);
            try { entries.Add(ReadEntry(folder, record)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                entries.Add(new() { Id = folder.Name, State = PluginState.Invalid, Errors = [$"Cannot read the plugin's folder: {ex.Message}"] });
            }
        }
        return entries;
    }

    PluginEntry ReadEntry(DirectoryInfo folder, PluginStateRecord? record)
    {
        var id = folder.Name;
        PluginEntry Invalid(string error, string? version = null) => new()
        {
            Id = id,
            State = record?.PendingUninstall == true ? PluginState.PendingUninstall : PluginState.Invalid,
            Version = version,
            Errors = [error],
        };

        if (!PluginManifestValidator.IsValidId(id)) return Invalid($"The folder name '{id}' is not a plugin id.");
        // A link could point anywhere, a workspace included: only what was really installed here is a plugin.
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return Invalid("The plugin's folder is a link.");

        var version = record?.ActiveVersion ?? record?.PendingVersion ?? HighestVersion(folder);
        if (version is null) return Invalid("No installed version was found.");
        var directory = new DirectoryInfo(Path.Combine(folder.FullName, version));
        if (!directory.Exists) return Invalid($"Version {version} is missing.", version);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return Invalid("The version's folder is a link.", version);

        PluginManifest? manifest = null;
        List<string> errors = [];
        var manifestPath = Path.Combine(directory.FullName, PluginManifest.FileName);
        try
        {
            using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > _limits.MaxManifestBytes) errors.Add($"{PluginManifest.FileName}: Larger than the {_limits.MaxManifestBytes} byte limit.");
            else
            {
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                var parsed = PluginManifest.Parse(bytes);
                manifest = parsed.Manifest;
                errors.AddRange(parsed.Errors.Select(e => e.ToString()));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"Cannot read {PluginManifest.FileName}: {ex.Message}");
        }
        if (manifest is not null)
        {
            if (manifest.Id != id) errors.Add($"id: The manifest says '{manifest.Id}' but the folder is '{id}'.");
            if (manifest.Version != version) errors.Add($"version: The manifest says '{manifest.Version}' but the folder is '{version}'.");
            if (!File.Exists(Path.Combine(directory.FullName, manifest.EntryAssembly))) errors.Add($"entryAssembly: '{manifest.EntryAssembly}' is missing.");
        }

        return new()
        {
            Id = id,
            Version = version,
            PendingVersion = record?.PendingVersion,
            Directory = directory.FullName,
            Manifest = manifest,
            Errors = errors,
            Fault = record?.Fault,
            DeletesData = record is { PendingUninstall: true, DeleteData: true },
            State = (record, manifest, errors.Count) switch
            {
                ({ PendingUninstall: true }, _, _) => PluginState.PendingUninstall,
                ({ PendingVersion: not null }, _, _) => PluginState.PendingInstall,
                (_, null, _) or (_, _, > 0) => PluginState.Invalid,
                (_, { } m, _) when !PluginApiCompatibility.IsCompatible(m.ApiVersion, PluginApi.Version) => PluginState.Incompatible,
                ({ Fault: not null }, _, _) => PluginState.Faulted,
                ({ Enabled: true }, _, _) => PluginState.Enabled,
                // No record means the state file was lost or the folder was not put there by an install: nobody agreed to run this.
                _ => PluginState.Disabled,
            },
        };
    }

    static string? HighestVersion(DirectoryInfo folder)
    {
        string? best = null;
        foreach (var directory in folder.EnumerateDirectories())
            if (PluginManifestValidator.IsValidVersion(directory.Name) && (best is null || PluginVersion.Compare(directory.Name, best) > 0))
                best = directory.Name;
        return best;
    }

    /// <summary>A missing or unreadable state file reads as empty: plugins show as disabled, which is the safe way to be wrong. Names that could
    /// not have been installed are dropped, because this file decides what gets deleted.</summary>
    // NOTE: read-modify-write is locked within this process only, so two running instances can lose one's edit in a window of milliseconds;
    // a lock file around the three steps would close that if it ever matters. Each write is atomic, so the file itself is never torn.
    PluginStateFile LoadState()
    {
        PluginStateFile? state = null;
        try
        {
            var path = Path.Combine(Root, StateFileName);
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                state = JsonSerializer.Deserialize(stream, PluginJsonContext.Default.PluginStateFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Reads as empty, see above.
        }
        if (state?.Plugins is null) return new();
        foreach (var (id, record) in state.Plugins.ToList())
        {
            if (!PluginManifestValidator.IsValidId(id) || record is null)
            {
                state.Plugins.Remove(id);
                continue;
            }
            if (!PluginManifestValidator.IsValidVersion(record.ActiveVersion)) record.ActiveVersion = null;
            if (!PluginManifestValidator.IsValidVersion(record.PendingVersion)) record.PendingVersion = null;
        }
        return state;
    }

    void SaveState(PluginStateFile state)
    {
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, StateFileName);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(state, PluginJsonContext.Default.PluginStateFile));
        try
        {
            // Windows refuses to replace a file another instance has open for a moment, so try a few times.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5)
                {
                    Thread.Sleep(20);
                }
            }
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    void EmptyStaging()
    {
        var staging = Path.Combine(Root, StagingFolder);
        if (!Directory.Exists(staging)) return;
        foreach (var folder in Directory.EnumerateDirectories(staging)) TryDelete(folder);
    }

    /// <summary>Moves a folder out of the way, then deletes it. A rename works whole or fails whole (a loaded DLL fails it on Windows),
    /// so a plugin is never left half deleted; what the delete leaves behind goes at the next start.</summary>
    bool TryRetire(string folder, out string? why)
    {
        why = null;
        try
        {
            var staging = Path.Combine(Root, StagingFolder);
            Directory.CreateDirectory(staging);
            var retired = Path.Combine(staging, Guid.NewGuid().ToString("N"));
            Directory.Move(folder, retired);
            TryDelete(retired);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = ex.Message;
            return false;
        }
    }

    internal static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next start.
        }
    }

    internal static long CurrentProcessStartTicks()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }

    internal static bool IsProcessRunning(int pid, long? startTicks)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == startTicks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

/// <summary>Orders the versions a manifest allows: major.minor.patch with an optional -prerelease, by semantic versioning's rules.</summary>
public static class PluginVersion
{
    /// <summary>Below, at or above zero as <paramref name="a"/> is older than, the same as or newer than <paramref name="b"/>. A prerelease comes before its release.</summary>
    public static int Compare(string a, string b)
    {
        var (coreA, preA) = Split(a);
        var (coreB, preB) = Split(b);
        for (int i = 0, n = Math.Max(coreA.Length, coreB.Length); i < n; i++)
            if (CompareNumbers(i < coreA.Length ? coreA[i] : "0", i < coreB.Length ? coreB[i] : "0") is var c and not 0) return c;
        if (preA is null || preB is null) return (preA is null ? 1 : 0) - (preB is null ? 1 : 0);
        for (var i = 0; i < preA.Length && i < preB.Length; i++)
        {
            var (x, y) = (preA[i], preB[i]);
            var (xNumber, yNumber) = (x.All(char.IsAsciiDigit), y.All(char.IsAsciiDigit));
            var c = xNumber && yNumber ? CompareNumbers(x, y) : xNumber ? -1 : yNumber ? 1 : string.CompareOrdinal(x, y);
            if (c != 0) return c;
        }
        return preA.Length.CompareTo(preB.Length);
    }

    static (string[] Core, string[]? Prerelease) Split(string version)
    {
        var dash = version.IndexOf('-', StringComparison.Ordinal);
        return dash < 0 ? (version.Split('.'), null) : (version[..dash].Split('.'), version[(dash + 1)..].Split('.'));
    }

    /// <summary>By digits, because the manifest puts no limit on how large a number is.</summary>
    static int CompareNumbers(string a, string b)
    {
        var (x, y) = (a.TrimStart('0'), b.TrimStart('0'));
        return x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y);
    }
}
