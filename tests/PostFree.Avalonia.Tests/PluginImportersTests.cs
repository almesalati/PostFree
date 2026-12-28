using System.Diagnostics;
using System.Runtime.Loader;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Model;
using PostFree.Core.Plugins;
using PostFree.Core.Storage;
using PostFree.Core.Tests;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Real importers through real load contexts and the app's import flow. Sets the static <see cref="PluginService.Current"/> and the dialog override, so it runs apart and resets them.</summary>
[Collection(PluginTestCollection.Name)]
public sealed class PluginImportersTests : IDisposable
{
    const string Modes = """{ "importers": [{ "id": "importer", "title": "Modes|files", "fileExtensions": [".modes", ".md.txt"] }] }""";

    readonly PluginTestFolder _folder = new();
    readonly RecordingBridge _bridge = new();
    readonly string _id = "com.example.t" + Guid.NewGuid().ToString("N");
    readonly string _root;

    public PluginImportersTests() => _root = Path.Combine(_folder.Path, "ws");

    public void Dispose()
    {
        PluginService.Current = null;
        Ui.ContentDialogOverride = null;
        _folder.Dispose();
    }

    string CollectionsDir => Path.Combine(_root, "collections");

    async Task<PluginService> Start(string contributions = Modes, string entryType = "ImporterModesPlugin")
    {
        var result = await new PluginCatalog(_folder.Root).InstallAsync(PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: _id, entryType: entryType, contributions: contributions)));
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        return PluginService.Current = await PluginService.StartAsync(_folder.Root, false, _bridge);
    }

    async Task<WorkspaceViewModel> OpenWorkspace()
    {
        WorkspaceStore.Create(_root, "Imports");
        return new(await Task.Run(() => WorkspaceViewModel.Load(_root)));
    }

    string File_(string mode, string name = "input.modes")
    {
        var path = Path.Combine(_folder.Path, name);
        File.WriteAllText(path, mode + "\n");
        return path;
    }

    /// <summary>Imports through the app's flow and returns the text of the summary dialog.</summary>
    static async Task<string> Import(WorkspaceViewModel ws, string path, bool cancel = false)
    {
        string summary = "";
        Ui.ContentDialogOverride = dialog =>
        {
            if (dialog.CloseButtonText == "Cancel" && !cancel) return new TaskCompletionSource<FAContentDialogResult>().Task; // stays open until the work ends
            if (dialog.CloseButtonText != "Cancel") summary = (string)dialog.Content!;
            return Task.FromResult(FAContentDialogResult.None);
        };
        await ws.ImportFilesAsync([path]);
        return summary;
    }

    [Fact]
    public async Task Listing_importers_runs_no_plugin_code()
    {
        var service = await Start();

        Assert.Equal("importer", service.Importers.Single().Id);
        Assert.Equal(_id, service.ImporterFor("C:/x/file.MODES")!.PluginId);
        Assert.NotNull(service.ImporterFor("file.md.txt"));
        Assert.Null(service.ImporterFor("file.txt"));
        Assert.Equal("All supported files (*.json;*.modes;*.md.txt)|*.json;*.modes;*.md.txt|Postman (*.json)|*.json|Modes/files (*.modes;*.md.txt)|*.modes;*.md.txt|All files|*.*", service.ImportFilter("Postman (*.json)|*.json|All files|*.*"));
        Assert.DoesNotContain(AssemblyLoadContext.All, c => c.Name == "plugin:" + _id);
    }

    [Fact]
    public Task A_plugin_importer_writes_through_the_store_and_appears_in_the_workspace() => Sta.Run(async () =>
    {
        await Start();
        var ws = await OpenWorkspace();

        var summary = await Import(ws, File_("good"));

        Assert.Contains("input.modes (Test plugin)", summary);
        Assert.Contains("Collection \"Imported\": 2 requests in 1 folder", summary);
        Assert.Contains("skipped a part", summary);
        Assert.Contains("with  control", summary);
        Assert.Equal("Imported", ws.Workspace.Collections.Single().Name);

        var loaded = new WorkspaceStore(_root).Load().Collections.Single();
        Assert.Equal("Imported", loaded.Name);
        Assert.Equal("List", loaded.Requests.Single().Name);
        var create = loaded.Folders.Single().Requests.Single();
        Assert.Equal(("Create", "POST", "{{base}}/items"), (create.Name, create.Method, create.Url));
        Assert.Equal(BodyMode.Json, create.Body.Mode);
        Assert.Equal("""{"a":1}""", create.Body.Raw);
        Assert.Equal(("Content-Type", "application/json"), (create.Headers.Single().Key, create.Headers.Single().Value));
        Assert.DoesNotContain((byte)'\r', File.ReadAllBytes(create.Path)); // the store's own format
        await ws.FlushOnExit();
    });

    [Theory]
    [InlineData("throw", "this file is bad")]
    [InlineData("null", "returned nothing")]
    [InlineData("nothing", "found nothing")]
    [InlineData("no-name", "no name")]
    [InlineData("null-name", "no name")]
    [InlineData("long-name", "a name over")]
    [InlineData("control-name", "control or formatting")]
    [InlineData("dot-git", ".git")]
    [InlineData("null-folder", "empty folder")]
    [InlineData("null-request", "empty request")]
    [InlineData("bad-method", "invalid method")]
    [InlineData("null-url", "unusable URL")]
    [InlineData("huge-url", "unusable URL")]
    [InlineData("bad-header", "unusable header")]
    [InlineData("too-many-headers", "more than 500 headers")]
    [InlineData("huge-body", "a body over")]
    [InlineData("deep", "nested deeper")]
    [InlineData("cycle", "nested deeper")]
    [InlineData("bomb", "more than 100,000 items")]
    [InlineData("endless", "more than 100,000 items")]
    [InlineData("lying-list", "the list exploded")]
    public Task A_failing_or_hostile_importer_shows_a_message_and_writes_nothing(string mode, string message) => Sta.Run(async () =>
    {
        await Start();
        var ws = await OpenWorkspace();
        var before = Tree();

        var summary = await Import(ws, File_(mode));

        Assert.Contains("Could not import \"input.modes\"", summary);
        Assert.Contains("Test plugin", summary);
        Assert.Contains(message, summary);
        Assert.DoesNotContain("Collection \"", summary);
        Assert.Empty(ws.Workspace.Collections);
        Assert.Equal(before, Tree());
        await ws.FlushOnExit();
    });

    string[] Tree() => [.. Directory.EnumerateFileSystemEntries(_folder.Path, "*", SearchOption.AllDirectories).Where(p => p.StartsWith(CollectionsDir, StringComparison.Ordinal)).Order()];

    [Fact]
    public Task Path_tricks_in_names_stay_inside_the_workspace() => Sta.Run(async () =>
    {
        await Start();
        var ws = await OpenWorkspace();
        var outside = Directory.GetFileSystemEntries(_folder.Path).Order().ToArray();

        await Import(ws, File_("traversal"));

        Assert.Equal(3, ws.Workspace.Collections.Count);
        Assert.Equal(outside, Directory.GetFileSystemEntries(_folder.Path).Where(p => !p.EndsWith("input.modes", StringComparison.Ordinal)).Order().ToArray());
        Assert.Contains(ws.Workspace.Collections, c => Path.GetFileName(c.Path) == "_NUL");
        Assert.Contains(ws.Workspace.Collections.SelectMany(c => c.Requests), r => Path.GetFileName(r.Path).StartsWith("_CON", StringComparison.Ordinal));
        Assert.Equal(3, new WorkspaceStore(_root).Load().Collections.Count);
        await ws.FlushOnExit();
    });

    [Theory]
    [InlineData("hang")]
    [InlineData("ignore-token")]
    public Task Cancelling_ends_the_wait_even_if_the_importer_ignores_the_token(string mode) => Sta.Run(async () =>
    {
        await Start();
        var ws = await OpenWorkspace();
        var before = Tree();

        var clock = Stopwatch.StartNew();
        var summary = await Import(ws, File_(mode), cancel: true);

        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Contains("was cancelled", summary);
        Assert.Empty(ws.Workspace.Collections);
        Assert.Equal(before, Tree());
        await ws.FlushOnExit();
    });

    [Fact]
    public Task A_plugin_that_cannot_start_shows_a_message() => Sta.Run(async () =>
    {
        await Start(entryType: "ThrowingPlugin");
        var ws = await OpenWorkspace();
        var summary = await Import(ws, File_("good"));
        Assert.Contains("could not start", summary);
        Assert.Contains("activation exploded", summary);
        Assert.Empty(ws.Workspace.Collections);
        await ws.FlushOnExit();
    });

    [Fact]
    public Task A_builtin_format_keeps_its_files_when_a_plugin_claims_the_extension() => Sta.Run(async () =>
    {
        await Start("""{ "importers": [{ "id": "importer", "title": "Modes", "fileExtensions": [".json"] }] }""");
        var ws = await OpenWorkspace();

        var postman = Path.Combine(_folder.Path, "postman.json");
        File.WriteAllText(postman, """{ "info": { "name": "From Postman" }, "item": [] }""");
        await Import(ws, postman);
        Assert.Equal("From Postman", ws.Workspace.Collections.Single().Name);
        Assert.DoesNotContain(AssemblyLoadContext.All, c => c.Name == "plugin:" + _id);

        await Import(ws, File_("good", "other.json"));
        Assert.Contains(ws.Workspace.Collections, c => c.Name == "Imported");
        await ws.FlushOnExit();
    });

    [Fact]
    public Task With_no_plugin_service_or_no_importer_the_import_flow_is_unchanged() => Sta.Run(async () =>
    {
        var ws = await OpenWorkspace();
        var postman = Path.Combine(_folder.Path, "postman.json");
        File.WriteAllText(postman, """{ "info": { "name": "P1" }, "item": [] }""");
        Assert.Contains("Collection \"P1\": 0 requests", await Import(ws, postman));

        var unknown = File_("anything");
        Assert.Contains("Could not import", await Import(ws, unknown));
        await ws.FlushOnExit();
    });
}
