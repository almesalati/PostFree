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
