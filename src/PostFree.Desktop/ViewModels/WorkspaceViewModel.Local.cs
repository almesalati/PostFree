using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>Everything read from disk to open a workspace; built off the UI thread by <see cref="WorkspaceViewModel.Load"/>.</summary>
public sealed record LoadedWorkspace(Workspace Workspace, LocalState State, CookieContainer Cookies, SessionFile? Session, IReadOnlyList<string> Notices);

/// <summary>The script-writable scopes of a <see cref="VariableContext"/> before a run, for <see cref="WorkspaceViewModel.PersistScriptChanges"/>.</summary>
public sealed record ScopeSnapshot(Dictionary<string, string> Environment, Dictionary<string, string> Globals, Dictionary<string, string> Collection)
{
    public static ScopeSnapshot Of(VariableContext v) => new(new(v.Environment), new(v.Globals), new(v.Collection));
}

/// <summary>Local-only state (.postfree/: current values, active environment, cookies, session), Postman import and the mock server.</summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>The local mock server panel, created on first use; its server outlives the dialog.</summary>
    public MockServerViewModel? Mocks { get; private set; }

    public MockServerViewModel GetMocks() => Mocks ??= new MockServerViewModel(this);

    /// <summary>
    /// Reads the workspace and its local files. Safe on any thread. Unreadable local files (state, cookies, session) are renamed
    /// to .bak and replaced by empty ones, with a notice: they never block opening the workspace.
    /// </summary>
    public static LoadedWorkspace Load(string root)
    {
        var t = Perf.Now;
        var workspace = new WorkspaceStore(root).Load();
        Perf.Log("workspace files read", t);
        List<string> notices = [];
        var state = Recover(() => LocalState.Load(workspace.Root), Path.Combine(workspace.Root, WorkspaceStore.LocalDir, "state.json"), notices);
        var cookies = Recover(() => CookieJar.Load(workspace.Root), CookieJar.FilePath(workspace.Root), notices);
        // The scripted perf scenario starts from an empty session so runs compare.
        var session = Perf.Auto ? null : Recover(() => SessionFile.Read(workspace.Root), SessionFile.PathFor(workspace.Root), notices);
        return new LoadedWorkspace(workspace, state, cookies, session, notices);
    }

    static T Recover<T>(Func<T> read, string path, List<string> notices)
    {
        try { return read(); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException or CookieException)
        {
            try { File.Move(path, path + ".bak", overwrite: true); }
            catch (Exception io) when (io is IOException or UnauthorizedAccessException) { /* read() below retries the same file */ }
            notices.Add($"{Path.GetFileName(path)} was unreadable and was moved to {Path.GetFileName(path)}.bak.");
            try { return read(); }
            catch (Exception again) when (again is JsonException or InvalidDataException or NotSupportedException or CookieException or IOException)
            {
                throw new IOException($"{path} is unreadable and could not be set aside.", again);
            }
        }
    }

    Task _cookieSave = Task.CompletedTask;

    /// <summary>Written on the pool; <see cref="FlushLocalFiles"/> finishes it when the workspace closes.</summary>
    public void SaveCookies() => _ = TryLocalAsync(_cookieSave = Task.Run(() => CookieJar.Save(Engine.Cookies, Workspace.Root)));

    /// <summary><inheritdoc cref="SaveCookies"/></summary>
    public void SaveState() => _ = TryLocalAsync(State.SaveAsync());

    /// <summary>Writes the local state and cookies that are not on disk yet. Waits for the disk: on the UI thread only at app exit.</summary>
    void FlushLocalFiles()
    {
        State.Flush();
        if (!_cookieSave.IsCompletedSuccessfully) CookieJar.Save(Engine.Cookies, Workspace.Root);
    }

    /// <summary>App exit: the process ends next, so nothing may be left to the pool.</summary>
    internal void FlushLocalNow()
    {
        try { FlushLocalFiles(); }
        catch (Exception ex) when (IsSaveError(ex)) { /* the window is gone: nobody left to tell */ }
    }

    static bool IsSaveError(Exception ex) => ex is IOException or UnauthorizedAccessException or CryptographicException;

    /// <summary>A failed save sets <see cref="Notice"/>.</summary>
    async Task TryLocalAsync(Task save)
    {
        try { await save; }
        catch (Exception ex) when (IsSaveError(ex))
        {
            Notice = $"Could not save local state: {ex.Message}";
        }
    }

    partial void OnSelectedEnvironmentChanged(EnvironmentModel value)
    {
        if (value is null) return;
        RememberEnvironmentChoice();
        if (State.ActiveEnvironmentId == ActiveEnvironment?.Id) return;
        State.ActiveEnvironmentId = ActiveEnvironment?.Id;
        SaveState();
    }

    /// <summary>
    /// Postman-style: environment, global and collection values changed by scripts during a run become local current values
    /// (secrets stay secret). <paramref name="before"/> is taken before the run; <paramref name="env"/> is the environment it ran
    /// with (none: <c>pf.environment</c> values are kept for "No environment").
    /// </summary>
    // NOTE: script-set globals, collection variables and "No environment" values are applied but not listed in an editor;
    // a current-value column in the globals and collection variable editors is the upgrade.
    public void PersistScriptChanges(VariableContext vars, ScopeSnapshot before, TreeItem item, EnvironmentModel? env)
    {
        var log = new List<string>();
        var envChanged = Persist(vars.Environment, before.Environment, env?.Id ?? LocalState.NoEnvironmentScope,
            key => env?.Variables.Any(v => v.Key == key && v.Secret) == true, env is null ? "No environment (none selected)" : $"Environment \"{env.Name}\"", log);
        var changed = Persist(vars.Globals, before.Globals, LocalState.GlobalsScope, _ => false, "Globals", log)
            | Persist(vars.Collection, before.Collection, item.Collection.Id, _ => false, $"Collection \"{item.Collection.Name}\"", log)
            | envChanged;
        if (!changed) return;
        SaveState();
        if (envChanged && env is not null && Engine.ScriptOptions.PersistToInitialValues && PersistInitial(env, vars.Environment, before.Environment))
        {
            Store.Save(env); // unchanged bytes are skipped
            Changed($"Script values in {env.Name}");
            log.Add($"Initial values of \"{env.Name}\" updated (shared)");
        }
        if (envChanged && env is not null) Publish(env, ChangeKind.Updated, remote: false);
        // Says what the script changed and where, so a pf.environment.set is never a silent mystery.
        Console.Add([new ConsoleEntry(ConsoleLevel.Info, "Script variables (current values, this machine only): " + string.Join("; ", log), item.Name, DateTime.Now)]);
    }

    bool Persist(Dictionary<string, string> now, IReadOnlyDictionary<string, string> before, Guid scope, Func<string, bool> secret, string scopeName, List<string> log)
    {
        List<string>? lines = null;
        foreach (var (key, value) in now)
        {
            if (before.TryGetValue(key, out var old) && old == value) continue;
            var isSecret = secret(key);
            State.Set(scope, key, value, isSecret, fromScript: true);
            (lines ??= []).Add($"{key} = {(isSecret ? "••••••" : Shorten(MaskSecrets(value)))}");
        }
        foreach (var key in before.Keys.Where(k => !now.ContainsKey(k)))
        {
            State.Remove(scope, key);
            (lines ??= []).Add($"{key} unset");
        }
        if (lines is null) return false;
        log.Add($"{scopeName}: {string.Join(", ", lines)}");
        return true;

        static string Shorten(string v) => v.Length <= 80 ? v : v[..80] + "…";
    }

    /// <summary>Preferences → Scripting "Scripts update initial values": the run's environment changes become shared initial
    /// values too, except for secret variables. True when <paramref name="env"/> changed.</summary>
    // NOTE: pf.environment.unset/clear change only current values; the shared variable stays. Removing it is the upgrade if wanted.
    static bool PersistInitial(EnvironmentModel env, Dictionary<string, string> now, IReadOnlyDictionary<string, string> before)
    {
        var changed = false;
        foreach (var (key, value) in now)
        {
            if (before.TryGetValue(key, out var old) && old == value) continue;
            if (env.Variables.FirstOrDefault(v => v.Key == key) is not { } variable) env.Variables.Add(new EnvVariable { Key = key, Value = value });
            else if (variable.Secret || variable.Value == value) continue;
            else variable.Value = value;
            changed = true;
        }
        return changed;
    }

    /// <summary>Sets <paramref name="key"/>'s current value in the active environment, as a script would (local, never committed).</summary>
    public void SetEnvironmentValue(string key, string value)
    {
        if (ActiveEnvironment is not { } env) return;
        State.Set(env.Id, key, value, env.Variables.Any(v => v.Key == key && v.Secret), fromScript: true);
        SaveState();
        Publish(env, ChangeKind.Updated, remote: false);
    }

    /// <summary>What <c>{{key}}</c> resolves to in <paramref name="env"/> alone: the current value, else the initial (or its folder's).</summary>
    public string? EffectiveValue(string key, EnvironmentModel? env) => State.CurrentValue(env?.Id ?? LocalState.NoEnvironmentScope, key) ?? InitialValue(key, env);

    static string? InitialValue(string key, EnvironmentModel? env) =>
        (env?.Variables.LastOrDefault(v => v.Enabled && v.Key == key) ?? env?.Inherited.LastOrDefault(v => v.Enabled && v.Key == key))?.Value;

    /// <summary>Sets a current value by hand (this computer only); empty, or the same as the initial value, clears it. No environment: the values scripts keep without one.</summary>
    public void SetCurrentValue(string key, string value, EnvironmentModel? env)
    {
        var scope = env?.Id ?? LocalState.NoEnvironmentScope;
        var secret = env?.Variables.Any(v => v.Key == key && v.Secret) == true;
        if (value.Length == 0 || !secret && value == InitialValue(key, env)) State.Remove(scope, key);
        else State.Set(scope, key, value, secret);
        SaveState();
        Publish(env, ChangeKind.Updated, remote: false);
    }

    /// <summary>Workspace is being replaced or the app exits: persist the session, commit pending changes, end live sessions.</summary>
    public void Close() => _ = CloseAsync();

    /// <summary><see cref="Close"/>; completes when the pending auto-commit is in git.</summary>
    internal Task CloseAsync()
    {
        var flushed = FlushOnExit();
        foreach (var tab in Tabs) tab.OnClosed();
        Mocks?.Stop();
        _databases?.Close();
        _brokers?.Close();
        _proxmox?.Close();
        flushed = Task.WhenAll(flushed, CloseHosts());
        _ansible?.Close();
        flushed = Task.WhenAll(flushed, TryLocalAsync(Task.Run(FlushLocalFiles))); // again: closing the parts above can save state
        // After the final commit, so a reopen (this or another window) never races it.
        return OpenLock is { } held ? flushed.ContinueWith(_ => held.Dispose(), TaskScheduler.Default) : flushed;
    }

    /// <summary>The workspace's <see cref="WorkspaceLock"/> while it is open here; released by <see cref="CloseAsync"/>.</summary>
    public IDisposable? OpenLock { get; init; }

    // ---- Import (Postman, Insomnia, OpenAPI/Swagger, cURL) ----

    public const string ImportFilter = "Postman, Insomnia, OpenAPI, cURL or a PostFree bundle (*.json;*.yaml;*.yml;*.txt;*.zip)|*.json;*.yaml;*.yml;*.txt;*.zip|All files|*.*";

    public async Task ImportAsync()
    {
        var files = await Ui.PickOpenFilesAsync("Import (Postman, Insomnia, OpenAPI, cURL)", PluginService.Current?.ImportFilter(ImportFilter) ?? ImportFilter);
        if (files.Count > 0) await ImportFilesAsync(files);
    }

    /// <summary>A node and its subtree for an item not yet in the workspace; pure, so it runs off the UI thread.</summary>
    TreeNodeViewModel BuildNode(TreeItem item)
    {
        var node = new TreeNodeViewModel(item, this);
        if (item is Folder f)
            foreach (var c in f.Folders.Concat<TreeItem>(f.Requests)) node.Children.Add(BuildNode(c));
        return node;
    }

    /// <summary>
    /// <see cref="Committed"/> for a new collection (its prebuilt <paramref name="node"/>) appended at the end, without the full-tree
    /// <see cref="SyncTree"/>: only the new items and nodes are indexed (a 7,000-request import: a few ms, not a whole re-sync).
    /// </summary>
    void AdoptCollection(TreeNodeViewModel node, string commitMessage)
    {
        var collection = (Folder)node.Item;
        Workspace.Collections.Add(collection);
        _mutations++;
        Index(node);
        Roots.Add(node);
        if (SearchText.Length > 0) ScheduleFilter(SearchText, immediate: true); // filtered lists are snapshots
        Publish(collection, ChangeKind.Created, remote: false);
        Changed(commitMessage);
        SessionChanged();

        void Index(TreeNodeViewModel n)
        {
            _items.TryAdd(n.Item.Id, n.Item);
            _nodes[n.Item.Id] = n;
            foreach (var c in n.Children) Index(c);
        }
    }

    /// <summary>Adds what an import wrote to the live model.</summary>
    void Adopt(ImportResult result, IReadOnlyList<TreeNodeViewModel> nodes, string name)
    {
        var t = Perf.Now;
        foreach (var node in nodes) AdoptCollection(node, $"Import {name}");
        Perf.Log("import adopt (UI thread)", t);
        foreach (var (owner, secrets) in result.Secrets)
            foreach (var (key, value) in secrets) State.Set(owner, key, value, secret: true);
        // A collection that came with one environment starts on it; among several, which one is the user's pick.
        var only = result.Environments.Where(e => e.CollectionId is not null).GroupBy(e => e.CollectionId!.Value).Where(g => g.Count() == 1).ToList();
        foreach (var g in only) State.Set(LocalState.EnvironmentChoiceScope, g.Key.ToString(), g.Single().Id.ToString());
        if (result.Secrets.Count > 0 || only.Count > 0) SaveState();
        foreach (var env in result.Environments)
        {
            Workspace.Environments.Add(env);
            Publish(env, ChangeKind.Created, remote: false);
        }
        if (result.Environments.Count == 0) return;
        RefreshEnvironments();
        Changed($"Import {name}");
    }

    /// <summary>Detects each file's format, imports it on the pool and adopts the new items here; then shows one <see cref="ImportReport"/>.</summary>
    internal async Task ImportFilesAsync(IEnumerable<string> files)
    {
        var list = files.ToList();
        // PostFree bundles (a zip with its manifest) import as workspace files; the rest by their format.
        var bundles = list.Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && WorkspaceStore.IsBundle(f)).ToList();
        foreach (var b in bundles) await ImportBundleAsync(b);
        var rest = list.Except(bundles).ToList();
        if (rest.Count > 0)
            await ImportAsync(rest.Select(f => (Path.GetFileName(f), (Func<Task<string>>)(() => File.ReadAllTextAsync(f)), (string?)f)), summary: true);
    }

    /// <summary>The sample collection embedded in the app (Postman format, through the importer), revealed in the sidebar.</summary>
    public Task AddSamplesAsync() => ImportAsync([(SamplesResource, async () =>
    {
        await using var stream = typeof(WorkspaceViewModel).Assembly.GetManifestResourceStream(SamplesResource)!;
        return await new StreamReader(stream).ReadToEndAsync();
    }, null)], summary: false);

    const string SamplesResource = "samples.postman_collection.json";

    /// <param name="sources">Path: the file on disk, for a plugin importer that claims its extension; null for a source that is not a file.</param>
    async Task ImportAsync(IEnumerable<(string Name, Func<Task<string>> Read, string? Path)> sources, bool summary)
    {
        Perf.Command("import");
        List<Folder> added = [];
        List<EnvironmentModel> loose = []; // from files without a collection
        List<ImportedFile> report = [];
        var cancelled = false;
        foreach (var (fileName, read, path) in sources)
        {
            if (cancelled)
            {
                report.Add(new(fileName, null, $"\"{fileName}\" was not read, because the import was cancelled before it."));
                continue;
            }
            var plugins = path is null ? null : PluginService.Current;
            var importer = plugins?.ImporterFor(path!);
            using var cancel = importer is null ? null : new CancellationTokenSource();
            // Parse and write files on the pool against a scratch copy of the lists; adopt the new items here on the UI thread.
            var scratch = new Workspace { Root = Workspace.Root, Info = Workspace.Info };
            scratch.Collections.AddRange(Workspace.Collections);
            scratch.Environments.AddRange(Workspace.Environments);
            try
            {
                var work = Task.Run(async () =>
                {
                    var imported = (importer is null ? null : await plugins!.ImportAsync(importer, Store, scratch, path!, cancel!.Token))
                        ?? ImportDetector.Import(Store, scratch, await read(), fileName, path);
                    return (imported, imported.Collections.Select(BuildNode).ToList()); // thousands of row view-models: built here too
                });
                if (importer is not null) await Ui.OfferCancelAsync("Import", $"\"{importer.PluginName}\" is reading {fileName}.", work, cancel!.Cancel);
                var (result, nodes) = await work;
                var copies = result.Collections.Select(c => c.Name).Where(n => Workspace.Collections.Any(c => c.Name == n)).Distinct().ToList();
                Adopt(result, nodes, fileName);
                added.AddRange(result.Collections);
                if (result.Collections.Count == 0) loose.AddRange(result.Environments);
                report.Add(new(fileName, result, Plugin: result.Format == ImportFormat.Unknown ? importer?.PluginName : null, Copies: copies));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                report.Add(new(fileName, null, $"Could not import \"{fileName}\": {ex.Message}"));
            }
            catch (OperationCanceledException)
            {
                report.Add(new(fileName, null, $"Import of \"{fileName}\" was cancelled. Nothing was added from it."));
                cancelled = true;
            }
        }
        // Environment files picked together with one collection are that collection's; on their own they stay shared.
        if (added.Count == 1) foreach (var env in loose) LockEnvironment(env, added[0]);
        // The sidebar lists the selected collection's requests and environments: select the new one, so what was imported shows.
        if (added.Count > 0 && !Sidebar.ShowAll) Sidebar.SelectCollection(added[0]);
        if (!summary && report.All(f => f.Result is { Warnings.Count: 0 })) return;
        await Ui.AlertAsync(ImportReport.Title(report), ImportReport.Text(report));
    }
}
