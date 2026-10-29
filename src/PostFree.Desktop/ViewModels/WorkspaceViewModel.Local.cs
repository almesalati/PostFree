using System.IO;
using System.Net;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>Everything read from disk to open a workspace; built off the UI thread by <see cref="WorkspaceViewModel.Load"/>.</summary>
public sealed record LoadedWorkspace(Workspace Workspace, LocalState State, CookieContainer Cookies, SessionFile? Session, IReadOnlyList<string> Notices);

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

    public void SaveCookies() => TryLocal(() => CookieJar.Save(Engine.Cookies, Workspace.Root));

    public void SaveState() => TryLocal(State.Save);

    void TryLocal(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice = $"Could not save local state: {ex.Message}";
        }
    }

    partial void OnSelectedEnvironmentChanged(EnvironmentModel value)
    {
        if (value is null || State.ActiveEnvironmentId == ActiveEnvironment?.Id) return;
        State.ActiveEnvironmentId = ActiveEnvironment?.Id;
        SaveState();
    }

    /// <summary>
    /// Postman-style: environment values changed by scripts during a run become local current values
    /// (secrets stay secret). <paramref name="before"/> is <c>vars.Environment</c> as it was before the run.
    /// </summary>
    public void PersistEnvironmentChanges(VariableContext vars, IReadOnlyDictionary<string, string> before)
    {
        if (ActiveEnvironment is not { } env) return;
        var changed = false;
        foreach (var (key, value) in vars.Environment)
        {
            if (before.TryGetValue(key, out var old) && old == value) continue;
            State.Set(env.Id, key, value, env.Variables.Any(v => v.Key == key && v.Secret), fromScript: true);
            changed = true;
        }
        foreach (var key in before.Keys.Where(k => !vars.Environment.ContainsKey(k)))
        {
            State.Remove(env.Id, key);
            changed = true;
        }
        if (!changed) return;
        SaveState();
        Publish(env, ChangeKind.Updated, remote: false);
    }

    /// <summary>Sets <paramref name="key"/>'s current value in the active environment, as a script would (local, never committed).</summary>
    public void SetEnvironmentValue(string key, string value)
    {
        if (ActiveEnvironment is not { } env) return;
        State.Set(env.Id, key, value, env.Variables.Any(v => v.Key == key && v.Secret), fromScript: true);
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
        // After the final commit, so a reopen (this or another window) never races it.
        return OpenLock is { } held ? flushed.ContinueWith(_ => held.Dispose(), TaskScheduler.Default) : flushed;
    }

    /// <summary>The workspace's <see cref="WorkspaceLock"/> while it is open here; released by <see cref="CloseAsync"/>.</summary>
    public IDisposable? OpenLock { get; init; }

    // ---- Import (Postman, Insomnia, OpenAPI/Swagger, cURL) ----

    public const string ImportFilter = "Postman, Insomnia, OpenAPI or cURL (*.json;*.yaml;*.yml;*.txt)|*.json;*.yaml;*.yml;*.txt|All files|*.*";

    public async Task ImportAsync()
    {
        var files = await Ui.PickOpenFilesAsync("Import (Postman, Insomnia, OpenAPI, cURL)", ImportFilter);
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

    /// <summary>Detects each file's format, imports it on the pool and adopts the new items here; then shows one summary.</summary>
    internal Task ImportFilesAsync(IEnumerable<string> files) =>
        ImportAsync(files.Select(f => (Path.GetFileName(f), (Func<Task<string>>)(() => File.ReadAllTextAsync(f)))), summary: true);

    /// <summary>The sample collection embedded in the app (Postman format, through the importer), revealed in the sidebar.</summary>
    public Task AddSamplesAsync() => ImportAsync([(SamplesResource, async () =>
    {
        await using var stream = typeof(WorkspaceViewModel).Assembly.GetManifestResourceStream(SamplesResource)!;
        return await new StreamReader(stream).ReadToEndAsync();
    })], summary: false);

    const string SamplesResource = "samples.postman_collection.json";

    async Task ImportAsync(IEnumerable<(string Name, Func<Task<string>> Read)> sources, bool summary)
    {
        Perf.Command("import");
        TreeItem? reveal = null;
        int collections = 0, requests = 0, environments = 0;
        List<string> problems = [];
        foreach (var (fileName, read) in sources)
        {
            // Parse and write files on the pool against a scratch copy of the lists; adopt the new items here on the UI thread.
            var scratch = new Workspace { Root = Workspace.Root, Info = Workspace.Info };
            scratch.Collections.AddRange(Workspace.Collections);
            scratch.Environments.AddRange(Workspace.Environments);
            try
            {
                var (result, nodes) = await Task.Run(async () =>
                {
                    var imported = ImportDetector.Import(Store, scratch, await read(), fileName);
                    return (imported, imported.Collections.Select(BuildNode).ToList()); // thousands of row view-models: built here too
                });
                var t = Perf.Now;
                foreach (var node in nodes)
                {
                    AdoptCollection(node, $"Import {fileName}");
                    reveal ??= node.Item;
                }
                Perf.Log("import adopt (UI thread)", t);
                foreach (var env in result.Environments)
                {
                    Workspace.Environments.Add(env);
                    foreach (var (key, value) in result.Secrets.GetValueOrDefault(env.Id) ?? []) State.Set(env.Id, key, value, secret: true);
                    Publish(env, ChangeKind.Created, remote: false);
                }
                if (result.Secrets.Count > 0) SaveState();
                if (result.Environments.Count > 0)
                {
                    RefreshEnvironments();
                    Changed($"Import {fileName}");
                }
                (collections, requests, environments) = (collections + result.Collections.Count, requests + result.RequestCount, environments + result.Environments.Count);
                problems.AddRange(result.Warnings.Select(w => $"{fileName}: {w}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                problems.Add($"Could not import \"{fileName}\": {ex.Message}");
            }
        }
        if (reveal is not null) Reveal(reveal);
        if (!summary && problems.Count == 0) return;
        var text =$"Added {collections} collection(s), {requests} request(s) and {environments} environment(s).";
        // NOTE: long warning lists are cut to the first 20 lines. Upgrade path: a scrollable import report dialog.
        if (problems.Count > 0)
            text += "\n\n" + string.Join("\n", problems.Take(20)) + (problems.Count > 20 ? $"\n… and {problems.Count - 20} more" : "");
        await Ui.AlertAsync("Import", text);
    }
}
