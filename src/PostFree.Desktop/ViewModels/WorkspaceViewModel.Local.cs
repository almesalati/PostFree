using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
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
            State.Set(env.Id, key, value, env.Variables.Any(v => v.Key == key && v.Secret));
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

    // ---- Postman import ----

    public async Task ImportAsync()
    {
        var files = await Ui.PickOpenFilesAsync("Import Postman collection or environment", "Postman JSON (*.json)|*.json|All files|*.*");
        if (files.Count > 0) await ImportFilesAsync(files);
    }

    internal async Task ImportFilesAsync(IEnumerable<string> files)
    {
        Perf.Command("import");
        TreeItem? reveal = null;
        foreach (var file in files)
        {
            // Parse and write files on the pool against a scratch copy of the lists; adopt the new items here on the UI thread.
            var scratch = new Workspace { Root = Workspace.Root, Info = Workspace.Info };
            scratch.Collections.AddRange(Workspace.Collections);
            scratch.Environments.AddRange(Workspace.Environments);
            try
            {
                var (collection, env, secrets) = await Task.Run(async () =>
                {
                    var json = await File.ReadAllTextAsync(file);
                    return JsonNode.Parse(json) switch
                    {
                        JsonObject o when o["info"] is JsonObject && o["item"] is JsonArray =>
                            (PostmanConverter.ImportCollection(Store, scratch, json), (EnvironmentModel?)null, (IReadOnlyDictionary<string, string>?)null),
                        JsonObject o when o["values"] is JsonArray => ImportEnvironment(json),
                        _ => throw new InvalidDataException("Not a Postman v2.1 collection or environment export."),
                    };
                    (Folder?, EnvironmentModel?, IReadOnlyDictionary<string, string>?) ImportEnvironment(string json)
                    {
                        var (e, s) = PostmanConverter.ImportEnvironment(Store, scratch, json);
                        return (null, e, s);
                    }
                });
                if (collection is not null)
                {
                    Workspace.Collections.Add(collection);
                    Committed(collection, ChangeKind.Created, $"Import {Path.GetFileName(file)}");
                    reveal = collection;
                }
                if (env is not null)
                {
                    Workspace.Environments.Add(env);
                    foreach (var (key, value) in secrets ?? new Dictionary<string, string>()) State.Set(env.Id, key, value, secret: true);
                    if (secrets?.Count > 0) SaveState();
                    RefreshEnvironments();
                    Publish(env, ChangeKind.Created, remote: false);
                    Changed($"Import {Path.GetFileName(file)}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
            {
                await Ui.AlertAsync("PostFree", $"Could not import \"{Path.GetFileName(file)}\": {ex.Message}");
            }
        }
        if (reveal is not null) Reveal(reveal);
    }
}
