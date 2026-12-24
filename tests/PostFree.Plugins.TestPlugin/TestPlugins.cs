using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.Data.Sqlite;

namespace PostFree.Plugins.TestPlugin;

/// <summary>Registers everything the test manifest declares.</summary>
public sealed class FullPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(context.DataFolder);
        context.Logger.Log(PluginLogLevel.Info, "activating " + context.Plugin.Id);
        context.RegisterCommand("say", _ =>
        {
            context.Host.ShowNotice("hello");
            return Task.CompletedTask;
        });
        context.RegisterCommand("boom", _ => throw new InvalidOperationException("command failed"));
        context.RegisterCommand("hang", ct => Task.Delay(Timeout.Infinite, ct));
        context.RegisterCommand("hang-ignoring-token", _ => Task.Delay(Timeout.Infinite));
        context.RegisterCommand("open", ct => context.Host.OpenDocumentAsync("doc", "arg", ct));
        context.RegisterCommand("open-undeclared", ct => context.Host.OpenDocumentAsync("nope", null, ct));
        context.RegisterPane("pane", () => new object());
        context.RegisterDocument("doc", request => request);
        context.RegisterOptionsPage("options", () => new object());
        context.RegisterHostAction("host-action", (_, _) => Task.CompletedTask);
        context.RegisterRequestHook("hook", new HeaderHook());
        context.RegisterImporter("importer", new LineImporter());
        context.RegisterStatusBarItem("status").SetText("registered");
        context.RegisterRequestMenuItem("menu", (_, _) => Task.CompletedTask);
        context.RegisterResponseViewer("viewer", response => response);
        context.RegisterMcpTool("tool", async (arguments, ct) => $"{arguments.GetRawText()} {(await context.Host.Workspace.ListRequestsAsync(ct).ConfigureAwait(false)).Count}");
        return Task.CompletedTask;
    }
}

sealed class HeaderHook : IRequestHook
{
    public Task<PluginRequest?> BeforeSendAsync(PluginRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<PluginRequest?>(request with { Headers = [.. request.Headers, new("X-Test-Plugin", "1")] });

    public Task AfterResponseAsync(PluginRequest request, PluginResponse response, CancellationToken cancellationToken) => Task.CompletedTask;
}

sealed class LineImporter : IImporter
{
    public async Task<PluginImportResult> ImportAsync(PluginImportSource source, CancellationToken cancellationToken)
    {
        var lines = await File.ReadAllLinesAsync(source.FilePath, cancellationToken).ConfigureAwait(false);
        return new()
        {
            Collections = [new() { Name = "Lines", Requests = [.. lines.Select(url => new PluginImportRequest { Name = url, Method = "GET", Url = url })] }],
        };
    }
}

/// <summary>Registers one command and leaves out what the manifest also declares.</summary>
public sealed class PartialPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterCommand("say", _ => Task.CompletedTask);
        return Task.CompletedTask;
    }
}

public sealed class ThrowingPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken) => throw new InvalidOperationException("activation exploded");
}

public sealed class ThrowingConstructorPlugin : IPlugin
{
    public ThrowingConstructorPlugin() => throw new InvalidOperationException("constructor exploded");

    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class ThrowingStaticConstructorPlugin : IPlugin
{
    static ThrowingStaticConstructorPlugin() => throw new InvalidOperationException("static constructor exploded");

    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class NotAPlugin;

/// <summary>Waits on the budget's token, the polite way to overrun.</summary>
public sealed class HangingPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
}

/// <summary>Holds its thread and ignores the token, then tries to register after the budget ended.</summary>
public sealed class BlockingPlugin : IPlugin
{
    public static Exception? LateRegistrationError;

    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        Thread.Sleep(1500);
        try { context.RegisterCommand("say", _ => Task.CompletedTask); }
        catch (Exception ex) { LateRegistrationError = ex; }
        return Task.CompletedTask;
    }
}

/// <summary>Records what registering an undeclared id, a duplicate and a null do, and carries on.</summary>
public sealed class MisregisteringPlugin : IPlugin
{
    public static readonly List<Exception> Errors = [];

    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterCommand("say", _ => Task.CompletedTask);
        Try(() => context.RegisterCommand("not-declared", _ => Task.CompletedTask));
        Try(() => context.RegisterPane("say", () => new object()));
        Try(() => context.RegisterCommand("say", _ => Task.CompletedTask));
        Try(() => context.RegisterCommand("say", null!));
        return Task.CompletedTask;
    }

    static void Try(Action register)
    {
        try { register(); }
        catch (Exception ex) { Errors.Add(ex); }
    }
}

/// <summary>Lets a registration error escape: an undeclared id then fails the whole activation.</summary>
public sealed class UndeclaredPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterCommand("not-declared", _ => Task.CompletedTask);
        return Task.CompletedTask;
    }
}

/// <summary>Takes the process down mid-activation, the case the crash guard exists for. Run only in a throwaway process.</summary>
public sealed class CrashingPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        Environment.FailFast("Deliberate crash from the test plugin.");
        return Task.CompletedTask;
    }
}

/// <summary>One hook that does what the request's X-Hook-Mode header says, so the tests can reach every behaviour from one installed plugin.</summary>
public sealed class HookModesPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterRequestHook("hook", new ModeHook(context));
        return Task.CompletedTask;
    }
}

sealed class ModeHook(IPluginContext context) : IRequestHook
{
    public Task<PluginRequest?> BeforeSendAsync(PluginRequest r, CancellationToken ct)
    {
        var header = r.Headers.FirstOrDefault(h => h.Name == "X-Hook-Mode").Value ?? "";
        return header switch
        {
            "throw" => throw new InvalidOperationException("hook exploded with " + r.Headers.First(h => h.Name == "Authorization").Value),
            "hang" => Hang(ct),
            "ignore-token" => HangIgnoringToken(),
            "block" => Block(),
            "null-task" => null!,
            "unchanged" => Task.FromResult<PluginRequest?>(null),
            "same" => Task.FromResult<PluginRequest?>(r with { }),
            "bad-url" => Change(r with { Url = "file:///etc/passwd" }),
            "bad-method" => Change(r with { Method = "NOT A METHOD" }),
            "bad-header-name" => Change(r with { Headers = [.. r.Headers, new("bad name", "x")] }),
            "bad-header-value" => Change(r with { Headers = [.. r.Headers, new("X-Injected", "a\r\nX-Evil: 1")] }),
            "null-headers" => Change(r with { Headers = null! }),
            "lying-list" => Change(r with { Headers = new ThrowingList() }),
            "wrong-length" => Change(r with { Body = "longer than it says"u8.ToArray(), Headers = [.. r.Headers, new("Content-Length", "1")] }),
            "rewrite" => Change(r with
            {
                Method = "PUT",
                Url = r.Url + (r.Url.Contains('?') ? "&" : "?") + "signed=1",
                Headers = [.. r.Headers.Where(h => h.Name != "X-Remove"), new("X-Signature", "signed:" + r.Headers.First(h => h.Name == "Authorization").Value)],
                Body = "rewritten"u8.ToArray(),
            }),
            "no-body" => Change(r with { Body = default, StreamedBody = null }),
            "see" => Change(r with
            {
                Headers =
                [
                    .. r.Headers,
                    new("X-Seen-Name", r.Name ?? ""), new("X-Seen-Url", r.Url),
                    new("X-Seen-Auth", r.Headers.FirstOrDefault(h => h.Name == "Authorization").Value ?? ""),
                    new("X-Seen-Body", System.Text.Encoding.UTF8.GetString(r.Body.Span)), new("X-Seen-Streamed", r.StreamedBody ?? ""),
                    new("X-Seen-Type", r.Headers.FirstOrDefault(h => h.Name == "Content-Type").Value ?? ""),
                ],
            }),
            _ => Change(r with { Headers = [.. r.Headers, new("X-Order", r.Headers.FirstOrDefault(h => h.Name == "X-Order").Value + context.Plugin.Id[12])] }),
        };
    }

    static Task<PluginRequest?> Change(PluginRequest r) => Task.FromResult<PluginRequest?>(r);

    static async Task<PluginRequest?> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        return null;
    }

    static async Task<PluginRequest?> HangIgnoringToken()
    {
        await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
        return null;
    }

    static Task<PluginRequest?> Block()
    {
        Thread.Sleep(8000);
        return Task.FromResult<PluginRequest?>(null);
    }

    /// <summary>Leaves its mark in the plugin's data folder, where a test can look: it has no other way to reach the host.</summary>
    public Task AfterResponseAsync(PluginRequest request, PluginResponse response, CancellationToken cancellationToken) =>
        File.WriteAllTextAsync(Path.Combine(context.DataFolder, "after.txt"), $"{request.Method} {response.StatusCode} {System.Text.Encoding.UTF8.GetString(response.Body.Span)}", cancellationToken);
}

/// <summary>A list type a plugin wrote itself: the host must not assume reading it is safe.</summary>
sealed class ThrowingList : IReadOnlyList<PluginHeader>
{
    public int Count => throw new InvalidOperationException("the list exploded");
    public PluginHeader this[int index] => throw new InvalidOperationException("the list exploded");
    public IEnumerator<PluginHeader> GetEnumerator() => throw new InvalidOperationException("the list exploded");
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Takes a moment to activate, so a first send has something to wait for.</summary>
public sealed class SlowHookPlugin : IPlugin
{
    public async Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        context.RegisterRequestHook("hook", new ModeHook(context));
    }
}

/// <summary>Commands and a host action that run until cancelled, one that doesn't care about its token, and one that ends at once, for the status bar's running list.</summary>
public sealed class RunsPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterCommand("quick", _ => Task.CompletedTask);
        context.RegisterCommand("wait", async ct =>
        {
            using var told = ct.Register(() => context.Host.ShowNotice("token cancelled"));
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        });
        context.RegisterCommand("ignore", _ => Task.Delay(Timeout.Infinite, CancellationToken.None));
        context.RegisterHostAction("wait-host", (_, ct) => Task.Delay(Timeout.Infinite, ct));
        return Task.CompletedTask;
    }
}

/// <summary>One importer that does what the first line of the file says.</summary>
public sealed class ImporterModesPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterImporter("importer", new ModeImporter());
        return Task.CompletedTask;
    }
}

sealed class ModeImporter : IImporter
{
    static PluginImportRequest Get(string name = "R", string method = "GET", string url = "http://x") => new() { Name = name, Method = method, Url = url };
    static PluginImportFolder One(string name = "C", PluginImportRequest? request = null) => new() { Name = name, Requests = [request ?? Get()] };
    static PluginImportResult Result(params PluginImportFolder[] folders) => new() { Collections = folders };

    public async Task<PluginImportResult> ImportAsync(PluginImportSource source, CancellationToken ct)
    {
        var mode = (await File.ReadAllLinesAsync(source.FilePath, ct).ConfigureAwait(false))[0];
        switch (mode)
        {
            case "throw": throw new InvalidOperationException("this file is bad");
            case "hang": await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); break;
            case "ignore-token": await Task.Delay(Timeout.Infinite, CancellationToken.None).ConfigureAwait(false); break;
            case "null": return null!;
            case "nothing": return new();
            case "good":
                return new()
                {
                    Collections =
                    [
                        new()
                        {
                            Name = "Imported",
                            Folders = [new() { Name = "Sub", Requests = [new() { Name = "Create", Method = "post", Url = "{{base}}/items", Headers = [new("Content-Type", "application/json")], Body = """{"a":1}""" }] }],
                            Requests = [Get("List")],
                        },
                    ],
                    Warnings = ["skipped a part", "with\r\ncontrol"],
                };
            case "traversal": return Result(One(@"..\..\..\evil", Get("../../../../evil", url: "http://x")), One("/etc/passwd"), One("NUL", Get("CON")));
            case "dot-git": return Result(One(".git"));
            case "no-name": return Result(One("   "));
            case "null-name": return Result(new PluginImportFolder { Name = null! });
            case "long-name": return Result(One(new string('n', 1000)));
            case "control-name": return Result(One("a‮b"));
            case "null-folder": return new() { Collections = [null!] };
            case "null-request": return Result(new PluginImportFolder { Name = "C", Requests = [null!] });
            case "bad-method": return Result(One(request: Get(method: "NOT A METHOD")));
            case "null-url": return Result(One(request: Get(url: null!)));
            case "huge-url": return Result(One(request: Get(url: new string('u', 100_000))));
            case "bad-header": return Result(One(request: Get() with { Headers = [new("X", "a\r\nb")] }));
            case "too-many-headers": return Result(One(request: Get() with { Headers = [.. Enumerable.Repeat(new PluginHeader("X", "y"), 501)] }));
            case "huge-body": return Result(One(request: Get() with { Body = new string('b', 33 * 1024 * 1024) }));
            case "deep":
                var deep = One();
                for (var i = 0; i < 100; i++) deep = new() { Name = "D", Folders = [deep] };
                return Result(deep);
            case "cycle":
                var self = new List<PluginImportFolder>();
                var cycle = new PluginImportFolder { Name = "C", Folders = self };
                self.Add(cycle);
                return Result(cycle);
            case "bomb":
                var bomb = One();
                for (var i = 0; i < 15; i++) bomb = new() { Name = "B", Folders = [.. Enumerable.Repeat(bomb, 10)] };
                return Result(bomb);
            case "endless": return Result(new PluginImportFolder { Name = "C", Requests = new EndlessList() });
            case "lying-list": return new() { Collections = new ThrowingFolders() };
        }
        throw new InvalidOperationException("unknown mode " + mode);
    }
}

sealed class ThrowingFolders : IReadOnlyList<PluginImportFolder>
{
    public int Count => throw new InvalidOperationException("the list exploded");
    public PluginImportFolder this[int index] => throw new InvalidOperationException("the list exploded");
    public IEnumerator<PluginImportFolder> GetEnumerator() => throw new InvalidOperationException("the list exploded");
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

sealed class EndlessList : IReadOnlyList<PluginImportRequest>
{
    public int Count => int.MaxValue;
    public PluginImportRequest this[int index] => new() { Name = "R", Method = "GET", Url = "http://x" };
    public IEnumerator<PluginImportRequest> GetEnumerator()
    {
        while (true) yield return this[0];
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>What the plugin sees from inside its load context. Hosts call these by reflection, so they share no types with the plugin but the contract.</summary>
public static class Diagnostics
{
    /// <summary>The contract type the plugin compiled against, for an identity comparison with the host's.</summary>
    public static Type ContractType => typeof(IPlugin);

    public static string ContractContext => AssemblyLoadContext.GetLoadContext(typeof(IPlugin).Assembly)!.Name!;

    public static string FrameworkContext => AssemblyLoadContext.GetLoadContext(typeof(System.Text.Json.JsonDocument).Assembly)!.Name!;

    public static string OwnContext => AssemblyLoadContext.GetLoadContext(typeof(Diagnostics).Assembly)!.Name!;

    /// <summary>The private Avalonia-named dependency: its context and file.</summary>
    public static string AddonLocation()
    {
        var assembly = typeof(TestAddon.TestAddon).Assembly;
        return $"{AssemblyLoadContext.GetLoadContext(assembly)!.Name}|{assembly.Location}|{TestAddon.TestAddon.Greeting}";
    }

    public static string SqliteManagedLocation()
    {
        var assembly = typeof(SqliteConnection).Assembly;
        return $"{AssemblyLoadContext.GetLoadContext(assembly)!.Name}|{assembly.Location}";
    }

    /// <summary>Runs SQL through the native library, then says which file that native library was loaded from.</summary>
    public static string SqliteNativeLocation()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "select sqlite_version()";
        var version = (string)command.ExecuteScalar()!;
        using var process = Process.GetCurrentProcess();
        // Not the managed SQLitePCLRaw.provider.e_sqlite3.dll, which has the same name in it.
        var modules = process.Modules.Cast<ProcessModule>().Where(m => m.ModuleName.StartsWith("e_sqlite3", StringComparison.OrdinalIgnoreCase) || m.ModuleName.StartsWith("libe_sqlite3", StringComparison.OrdinalIgnoreCase)).Select(m => m.FileName);
        return $"{version}|{string.Join('|', modules)}";
    }

    /// <summary>Touches each UI assembly the plugin compiled against; kept out of line because a host without them cannot run it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string UiAssemblies()
    {
        Assembly[] assemblies = [typeof(Avalonia.Controls.Control).Assembly, typeof(FluentIcons.Common.Symbol).Assembly, typeof(CommunityToolkit.Mvvm.ComponentModel.ObservableObject).Assembly];
        return string.Join('\n', assemblies.Select(a => $"{a.GetName().Name}|{AssemblyLoadContext.GetLoadContext(a)!.Name}"));
    }

    /// <summary>A real control created through the plugin's reference to the host's Avalonia.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object CreateControl() => new Avalonia.Controls.Border();
}
