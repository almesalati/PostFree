using System.Reflection;
using System.Runtime.Loader;
using PostFree.Core.Plugins;
using PostFree.Plugins;

// Usage: probe verify <plugins root> <package> | probe crash <plugins root> <package> | probe after-crash <plugins root>
// Prints one line per check; exit code 0 means all held.
var failures = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}{(detail.Length > 0 ? ": " + detail : "")}");
    if (!ok) failures++;
}

var (mode, root) = (args[0], args[1]);
var catalog = new PluginCatalog(root);

switch (mode)
{
    case "verify":
    {
        // A bundled host: these are empty only in a real single-file run, so this proves the probe tests what it claims to.
        Check("host assembly is bundled", typeof(Check_).Assembly.Location.Length == 0);
        Check("Core is bundled", typeof(PluginCatalog).Assembly.Location.Length == 0);
        Check("contract is bundled", typeof(IPlugin).Assembly.Location.Length == 0);
        Check("Avalonia is bundled", typeof(Avalonia.Controls.Control).Assembly.Location.Length == 0);

        var inspection = await PluginPackage.InspectAsync(args[2]);
        Check("inspect", inspection.IsValid, string.Join("; ", inspection.Errors));
        var installed = await catalog.InstallAsync(args[2]);
        Check("install", installed.IsValid, string.Join("; ", installed.Errors));
        var id = installed.Manifest!.Id;
        var report = await catalog.StartupAsync();
        Check("enabled after restart", report.Entries.Single(e => e.Id == id).State == PluginState.Enabled);

        var bridge = new ConsoleBridge();
        var runtime = new PluginRuntime(catalog, report, bridge);
        var activation = await runtime.ActivateAsync(id);
        Check("activate", activation.Succeeded, activation.Fault ?? "");
        if (!activation.Succeeded) break;
        Check("every contribution registered", activation.Errors.Count == 0, string.Join("; ", activation.Errors));
        var say = await runtime.InvokeAsync(id, "command say", TimeSpan.FromSeconds(30), activation.Commands["say"]);
        Check("command runs", say.Succeeded, say.Error ?? "");

        var folder = Path.Combine(catalog.Root, id, installed.Manifest.Version);
        var context = AssemblyLoadContext.All.Single(c => c.Name == "plugin:" + id);
        var plugin = context.Assemblies.Single(a => a.GetName().Name == "PostFree.Plugins.TestPlugin");
        var diagnostics = plugin.GetType("PostFree.Plugins.TestPlugin.Diagnostics")!;
        object? Call(string member) => diagnostics.GetProperty(member)?.GetValue(null) ?? diagnostics.GetMethod(member)!.Invoke(null, null);
        bool InFolder(string path) => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

        Check("plugin is in its own context", Equals(Call("OwnContext"), "plugin:" + id));
        Check("plugin assembly has a real path", InFolder(plugin.Location), plugin.Location);
        Check("same contract type as the host", ReferenceEquals(Call("ContractType"), typeof(IPlugin)));
        Check("contract from Default", Equals(Call("ContractContext"), "Default"));
        Check("framework from Default", Equals(Call("FrameworkContext"), "Default"));

        var ui = ((string)Call("UiAssemblies")!).Split('\n');
        foreach (var line in ui)
        {
            var parts = line.Split('|');
            Check($"{parts[0]} from Default", parts[1] == "Default", parts[1]);
        }
        Check("Avalonia is the host's copy", ui[0].StartsWith(typeof(Avalonia.Controls.Control).Assembly.GetName().Name + "|", StringComparison.Ordinal));
        var control = Call("CreateControl");
        Check("plugin's control is the host's Control type", control is Avalonia.Controls.Control, control?.GetType().FullName ?? "null");

        var addon = ((string)Call("AddonLocation")!).Split('|');
        Check("private dependency in the plugin's context", addon[0] == "plugin:" + id, addon[0]);
        Check("private dependency from the plugin's folder", InFolder(addon[1]), addon[1]);
        var sqlite = ((string)Call("SqliteManagedLocation")!).Split('|');
        Check("private package in the plugin's context", sqlite[0] == "plugin:" + id, sqlite[0]);
        Check("private package from the plugin's folder", InFolder(sqlite[1]), sqlite[1]);
        var native = ((string)Call("SqliteNativeLocation")!).Split('|');
        Check("native library works", native[0].Length > 0, "sqlite " + native[0]);
        Check("native library from the plugin's folder", native.Skip(1).Any(InFolder), string.Join(", ", native.Skip(1)));
        break;
    }
    case "crash":
    {
        var installed = await catalog.InstallAsync(args[2]);
        Check("install", installed.IsValid, string.Join("; ", installed.Errors));
        var runtime = new PluginRuntime(catalog, await catalog.StartupAsync(), new ConsoleBridge());
        var activation = await runtime.ActivateAsync(installed.Manifest!.Id);
        Check("the process should have died by now", false, activation.Fault ?? "no fault");
        break;
    }
    case "after-crash":
    {
        var report = await catalog.StartupAsync();
        var entry = report.Entries.Single();
        Check("crash reported", report.CrashedPlugins.SequenceEqual([entry.Id]));
        Check("plugin disabled", entry.State == PluginState.Faulted, $"{entry.State}: {entry.Fault}");
        var activation = await new PluginRuntime(catalog, report, new ConsoleBridge()).ActivateAsync(entry.Id);
        Check("not loaded again", !activation.Succeeded && !AssemblyLoadContext.All.Any(c => c.Name == "plugin:" + entry.Id));
        break;
    }
    default:
        Check("known mode", false, mode);
        break;
}

Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} CHECKS FAILED");
return failures == 0 ? 0 : 1;

sealed class ConsoleBridge : IPluginHostBridge
{
    public void ShowNotice(PluginIdentity plugin, string message, PluginNoticeKind kind) => Console.WriteLine($"     notice from {plugin.Id}: {message}");
    public Task OpenDocumentAsync(PluginIdentity plugin, string documentId, string? argument, CancellationToken ct) => Task.CompletedTask;
    public void Log(PluginIdentity plugin, PluginLogLevel level, string message, Exception? exception) => Console.WriteLine($"     log from {plugin.Id}: {level}: {message}");
    public Task<PluginAppState> GetAppStateAsync(CancellationToken ct) => Task.FromResult(new PluginAppState());
    public IDisposable WatchAppState(Action changed) => new MemoryStream();
    public void SetStatusBarText(PluginIdentity plugin, string itemId, string? text) { }
    public IPluginWorkspace Workspace => throw new NotSupportedException();
    public Task<string?> PromptAsync(PluginIdentity plugin, string title, string message, string? initialValue, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<bool> ConfirmAsync(PluginIdentity plugin, string title, string message, CancellationToken ct) => Task.FromResult(false);
    public Task CopyTextAsync(string text, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Names this assembly in the top-level program.</summary>
sealed class Check_;
