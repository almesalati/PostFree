using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using PostFree.Core.Plugins;
using PostFree.Plugins;

namespace PostFree.Core.Tests;

/// <summary>The plugin tests zip, unpack and load real assemblies, and some assert on elapsed time. A non-parallel collection runs after the
/// parallel ones, so they neither compete with other classes' timing guards nor suffer from them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PluginTestCollection
{
    public const string Name = "Plugin tests";
}

/// <summary>Shared by the plugin tests: temp folders, manifests, and packages built from the real test plugin's output.</summary>
internal sealed class PluginTestFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pf-plugin-tests", Guid.NewGuid().ToString("N"));
    public string Root => System.IO.Path.Combine(Path, "plugins");

    public PluginTestFolder() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        // Best effort: a loaded plugin's DLLs stay locked until the test process ends (load contexts are not collectible).
        try { Directory.Delete(Path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

internal static class PluginTestKit
{
    public const string TestPluginNamespace = "PostFree.Plugins.TestPlugin";
    public const string AllContributions = """
        {
          "commands": [
            { "id": "say", "title": "Tools/Test/Say hello", "icon": "Hand", "shortcut": "Ctrl+Alt+H" },
            { "id": "boom", "title": "Tools/Test/Boom" },
            { "id": "hang", "title": "Tools/Test/Hang" },
            { "id": "hang-ignoring-token", "title": "Tools/Test/Hang ignoring the token" },
            { "id": "open", "title": "Tools/Test/Open" },
            { "id": "open-undeclared", "title": "Tools/Test/Open undeclared" }
          ],
          "panes": [{ "id": "pane", "title": "Test pane", "icon": "Box" }],
          "documents": [{ "id": "doc", "title": "Test document" }],
          "optionsPages": [{ "id": "options", "title": "Test" }],
          "hostActions": [{ "id": "host-action", "title": "Test action" }],
          "requestHooks": [{ "id": "hook", "title": "Test hook" }],
          "importers": [{ "id": "importer", "title": "Test importer", "fileExtensions": [".lines"] }],
          "statusBarItems": [{ "id": "status", "title": "Test status", "icon": "Box", "command": "say" }],
          "requestMenuItems": [{ "id": "menu", "title": "Test entry", "icon": "Box" }],
          "responseViewers": [{ "id": "viewer", "title": "Test viewer", "contentTypes": ["application/x-foo", "image/*"] }],
          "mcpTools": [{ "id": "tool", "title": "Test tool", "description": "Counts." }]
        }
        """;
    public const string OneCommand = """{ "commands": [{ "id": "say", "title": "Tools/Say" }] }""";

    public static string Manifest(string id = "com.example.test", string version = "1.0.0", string entryType = "FullPlugin", string entryAssembly = "PostFree.Plugins.TestPlugin.dll",
        string? apiVersion = null, string contributions = "{}", string permissions = "[]") => $$"""
        {
          "id": "{{id}}",
          "name": "Test plugin",
          "version": "{{version}}",
          "publisher": "Example",
          "description": "Used by the tests.",
          "apiVersion": "{{apiVersion ?? PluginApi.Version}}",
          "entryAssembly": "{{entryAssembly}}",
          "entryType": "{{(entryType.Contains('.') ? entryType : TestPluginNamespace + "." + entryType)}}",
          "permissions": {{permissions}},
          "contributions": {{contributions}}
        }
        """;

    static string TestPluginBin => typeof(PluginTestKit).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "TestPluginBin").Value!;

    /// <summary>A package with this manifest and no real code: enough for everything short of loading it.</summary>
    public static string StubPackage(string folder, string manifest, Action<ZipArchive>? extra = null, string entryAssembly = "PostFree.Plugins.TestPlugin.dll")
    {
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".pfplugin");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Text(zip, "plugin.json", manifest);
        Text(zip, entryAssembly, "not really an assembly");
        extra?.Invoke(zip);
        return path;
    }

    /// <summary>A package of the real test plugin as built, with natives for this machine only (the others are megabytes nothing here uses).</summary>
    public static string RealPackage(string folder, string manifest, Func<string, bool>? includeFile = null)
    {
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".pfplugin");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Text(zip, "plugin.json", manifest);
        var bin = Path.GetFullPath(TestPluginBin);
        foreach (var file in Directory.EnumerateFiles(bin, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(bin, file).Replace('\\', '/');
            if (relative.StartsWith("runtimes/", StringComparison.Ordinal) && !relative.StartsWith($"runtimes/{RuntimeInformation.RuntimeIdentifier}/", StringComparison.Ordinal)) continue;
            if (relative.EndsWith(".pdb", StringComparison.Ordinal) || includeFile?.Invoke(relative) == false) continue;
            zip.CreateEntryFromFile(file, relative, CompressionLevel.Fastest);
        }
        return path;
    }

    public static void Text(ZipArchive zip, string name, string content)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(Encoding.UTF8.GetBytes(content));
    }
}

/// <summary>Records what the runtime asks of the app.</summary>
internal sealed class RecordingBridge : IPluginHostBridge
{
    readonly Lock _gate = new();
    public List<string> Notices { get; } = [];
    public List<string> Documents { get; } = [];
    public List<string> Logs { get; } = [];

    public void ShowNotice(PluginIdentity plugin, string message, PluginNoticeKind kind)
    {
        lock (_gate) Notices.Add($"{plugin.Id}: {kind}: {message}");
    }

    public Task OpenDocumentAsync(PluginIdentity plugin, string documentId, string? argument, CancellationToken ct)
    {
        lock (_gate) Documents.Add($"{plugin.Id}: {documentId}: {argument}");
        return Task.CompletedTask;
    }

    public void Log(PluginIdentity plugin, PluginLogLevel level, string message, Exception? exception)
    {
        lock (_gate) Logs.Add($"{plugin.Id}: {level}: {message}");
    }

    /// <summary>What <see cref="GetAppStateAsync"/> returns, and how many reads and watches there have been.</summary>
    public PluginAppState AppState { get; set; } = new();
    public int Reads => Volatile.Read(ref _reads);
    public int ActiveWatches => Volatile.Read(ref _watches);
    public List<string> StatusTexts { get; } = [];
    int _reads, _watches;
    Action? _changed;

    /// <summary>What the app does when a view-model it watches changes.</summary>
    public void Change(PluginAppState state)
    {
        AppState = state;
        _changed?.Invoke();
    }

    public Task<PluginAppState> GetAppStateAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _reads);
        return Task.FromResult(AppState);
    }

    public IDisposable WatchAppState(Action changed)
    {
        Interlocked.Increment(ref _watches);
        _changed = changed;
        return new Watch(this);
    }

    public void SetStatusBarText(PluginIdentity plugin, string itemId, string? text)
    {
        lock (_gate) StatusTexts.Add($"{itemId}: {text}");
    }

    /// <summary>Only listing works: what the app does is tested on the real bridge.</summary>
    public IPluginWorkspace Workspace { get; } = new EmptyWorkspace();
    public Task<string?> PromptAsync(PluginIdentity plugin, string title, string message, string? initialValue, CancellationToken ct) => Task.FromResult(initialValue);
    public Task<bool> ConfirmAsync(PluginIdentity plugin, string title, string message, CancellationToken ct) => Task.FromResult(true);
    public Task CopyTextAsync(string text, CancellationToken ct) => Task.CompletedTask;

    sealed class EmptyWorkspace : IPluginWorkspace
    {
        public Task<IReadOnlyList<PluginSavedRequest>> ListRequestsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<PluginSavedRequest>>([]);
        public Task<PluginRunResult> SendSavedAsync(Guid requestId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PluginRunResult> SendAsync(PluginImportRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task AddCollectionsAsync(PluginImportResult collections, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> GetVariableAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetVariableAsync(string name, string value, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    sealed class Watch(RecordingBridge bridge) : IDisposable
    {
        public void Dispose()
        {
            Interlocked.Decrement(ref bridge._watches);
            bridge._changed = null;
        }
    }
}
