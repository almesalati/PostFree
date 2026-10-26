using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>Local-only state (.postfree/: current values, active environment, cookies), Postman import and the mock server.</summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>The local mock server panel, created on first use; its server outlives the dialog.</summary>
    public MockServerViewModel? Mocks { get; private set; }

    public MockServerViewModel GetMocks() => Mocks ??= new MockServerViewModel(this);

    static CookieContainer LoadCookies(string root)
    {
        try { return CookieJar.Load(root); }
        catch (JsonException) { return new CookieContainer(); } // NOTE: a corrupt cookies.json is dropped rather than blocking the workspace
    }

    public void SaveCookies() => Try(() => CookieJar.Save(Engine.Cookies, Workspace.Root));

    public void SaveState() => Try(State.Save);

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
        Tabs.OfType<EnvironmentsTabViewModel>().FirstOrDefault()?.ReloadIfClean();
    }

    /// <summary>A tab saved <paramref name="item"/>: keep the mock server's matcher current.</summary>
    public void OnSaved(object? item)
    {
        if (item is TreeItem) Mocks?.Refresh();
    }

    /// <summary>Workspace is being replaced: end live sessions and stop the mock server.</summary>
    public void Close()
    {
        foreach (var tab in Tabs) tab.OnClosed();
        Mocks?.Stop();
    }

    // ---- Postman import ----

    public async Task ImportAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Postman collection or environment",
            Filter = "Postman JSON (*.json)|*.json|All files|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;

        TreeItem? reveal = null;
        foreach (var file in dlg.FileNames)
        {
            try
            {
                var json = await File.ReadAllTextAsync(file);
                switch (JsonNode.Parse(json))
                {
                    case JsonObject o when o["info"] is JsonObject && o["item"] is JsonArray:
                        reveal = PostmanConverter.ImportCollection(Store, Workspace, json);
                        break;
                    case JsonObject o when o["values"] is JsonArray:
                        var (env, secrets) = PostmanConverter.ImportEnvironment(Store, Workspace, json);
                        foreach (var (key, value) in secrets) State.Set(env.Id, key, value, secret: true);
                        if (secrets.Count > 0) SaveState();
                        break;
                    default:
                        throw new InvalidDataException("Not a Postman v2.1 collection or environment export.");
                }
                Changed($"Import {Path.GetFileName(file)}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
            {
                await Dialogs.ErrorAsync($"Could not import \"{Path.GetFileName(file)}\": {ex.Message}");
            }
        }
        RebuildTree(reveal);
        RefreshEnvironments();
        Tabs.OfType<EnvironmentsTabViewModel>().FirstOrDefault()?.ReloadIfClean();
    }
}
