using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using PostFree.Core.Plugins;
using PostFree.Core.Ssh;
using PostFree.Plugins;

namespace PostFree.Desktop.ViewModels;

/// <summary>A sidebar pane a plugin declares. <see cref="ToolId"/> is its dock id, which layouts save.</summary>
public sealed record PluginPane(string ToolId, string PluginId, string PaneId, string Title, string? Icon);

/// <summary>The shell's side of the plugins: starting them, what they contribute according to their manifests, and running their handlers so that a failure
/// reaches the user as a message and goes no further.</summary>
public sealed partial class PluginService
{
    /// <summary>Marks every id the shell makes for a plugin's contribution: dock tools and host actions.</summary>
    public const string ContributionPrefix = "plugin:";

    /// <summary>Asks to be started again with plugins on; a restarted app waits for this process (<c>--restarted-from=pid</c>) because its DLLs block an uninstall.</summary>
    public const string SafeModeFlag = "--no-plugins", RestartedFromFlag = "--restarted-from=";

    /// <summary>Loads a plugin from a build folder for this run: <c>--plugin-dev &lt;folder&gt;</c>, repeatable. The command line is the only way in: never settings, a file or a workspace.</summary>
    public const string DevelopmentFlag = "--plugin-dev";

    /// <summary>The folders after each <see cref="DevelopmentFlag"/>; an empty one when the flag ends the line. Null without the flag, which is every normal start.</summary>
    internal static List<string>? DevelopmentFolders(IReadOnlyList<string> args)
    {
        List<string>? folders = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i].Equals(DevelopmentFlag, StringComparison.OrdinalIgnoreCase))
                (folders ??= []).Add(i + 1 < args.Count ? args[++i] : "");
        return folders;
    }

    /// <summary>The arguments that aren't flags or a flag's folder: the workspaces asked for on the command line.</summary>
    public static IEnumerable<string> PositionalArguments(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i].Equals(DevelopmentFlag, StringComparison.OrdinalIgnoreCase)) i++;
            else if (!args[i].StartsWith("--", StringComparison.Ordinal)) yield return args[i];
        }
    }

    readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _shellProblems = new(StringComparer.Ordinal);

    /// <summary>Completes when <see cref="Current"/> is set, or plugins failed to start. Awaited after the first frame; it never faults.</summary>
    public static Task Ready { get; internal set; } = Task.CompletedTask;

    /// <summary>Why <see cref="Current"/> stayed null in this run, if startup failed.</summary>
    public static string? StartupFailure { get; private set; }

    /// <summary>How long a command or host action may run. No limit by default: the user started it, and the status bar shows it with Cancel.</summary>
    internal static TimeSpan HandlerBudget { get; set; } = Timeout.InfiniteTimeSpan;

    /// <summary>The commands and host actions running now.</summary>
    public PluginRunsViewModel Runs { get; } = new();

    /// <summary>Runs <see cref="StartAsync"/> off the UI thread. The caller does not wait: the window shows first, and its build-out awaits <see cref="Ready"/>.</summary>
    public static void BeginStartup(string root, IReadOnlyList<string> args) => Ready = Task.Run(async () =>
    {
        try
        {
            await WaitForPreviousRunAsync(args);
            Current = await StartAsync(root, args.Contains(SafeModeFlag, StringComparer.OrdinalIgnoreCase), PluginHostBridge.Instance, DevelopmentFolders(args));
            foreach (var entry in Current.Startup.Entries)
                if (entry.Development is { } development)
                    Perf.Line($"plugins: development plugin {entry.Id} {entry.Version} is {entry.State}, from {development.SourceFolder}, copied to {entry.Directory}, data in {development.DataFolder}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StartupFailure = ex.Message;
            Perf.Line("plugins: startup failed: " + ex.Message);
        }
    });

    static async Task WaitForPreviousRunAsync(IReadOnlyList<string> args)
    {
        if (args.FirstOrDefault(a => a.StartsWith(RestartedFromFlag, StringComparison.Ordinal)) is not { } flag || !int.TryParse(flag.AsSpan(RestartedFromFlag.Length), out var pid)) return;
        try
        {
            using var previous = Process.GetProcessById(pid);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await previous.WaitForExitAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            // Gone already, or it is taking too long: an uninstall that still fails is retried at the next start and reported.
        }
    }

    /// <summary>The panes of the plugins active in this run.</summary>
    public IReadOnlyList<PluginPane> Panes => field ??=
    [
        .. Active.OrderBy(e => e.Id, StringComparer.Ordinal).SelectMany(e => e.Manifest!.Contributions.Panes.Select(p => new PluginPane(ToolId(e.Id, p.Id), e.Id, p.Id, p.Title, p.Icon))),
    ];

    public static string ToolId(string pluginId, string contributionId) => $"{ContributionPrefix}{pluginId}/{contributionId}";

    public PluginManifest? ManifestOf(string pluginId) => Startup.Entries.FirstOrDefault(e => e.Id == pluginId)?.Manifest;

    public string NameOf(string pluginId) => ManifestOf(pluginId)?.Name ?? pluginId;

    /// <summary>What the shell found wrong with a plugin that its manifest could not say, such as a shortcut that lost to a built-in one.</summary>
    public IReadOnlyList<string> ShellProblems(string pluginId) => _shellProblems.TryGetValue(pluginId, out var problems) ? [.. problems] : [];

    public void AddShellProblem(string pluginId, string problem)
    {
        _shellProblems.GetOrAdd(pluginId, _ => new()).Enqueue(problem);
        PluginHostBridge.Instance.Log(new() { Id = pluginId, Name = NameOf(pluginId), Version = ManifestOf(pluginId)?.Version ?? "", Publisher = ManifestOf(pluginId)?.Publisher ?? "" }, PluginLogLevel.Warning, problem, null);
    }

    /// <summary>Activates on first use and runs a command. A failure is shown to the user; nothing is thrown.</summary>
    public Task RunCommandAsync(string pluginId, string commandId) =>
        UseAsync(pluginId, $"Command '{commandId}'", ManifestOf(pluginId)?.Contributions.Commands.FirstOrDefault(c => c.Id == commandId)?.TitlePath[^1] ?? commandId,
            a => a.Commands.GetValueOrDefault(commandId), (handler, ct) => handler(ct));

    /// <summary>Activates on first use and runs a host action with the host's public details, never its credentials.</summary>
    public Task RunHostActionAsync(string pluginId, string actionId, HostModel host) =>
        UseAsync(pluginId, $"Host action '{actionId}'", $"{ManifestOf(pluginId)?.Contributions.HostActions.FirstOrDefault(a => a.Id == actionId)?.Title ?? actionId} on {host.Name}",
            a => a.HostActions.GetValueOrDefault(actionId), (handler, ct) => handler(ToPluginHost(host), ct));

    internal static PluginHostInfo ToPluginHost(HostModel host) => new()
    {
        Id = host.Id, Name = host.Name, Address = host.Address, Port = host.SshPort, User = host.User, Environment = host.Environment, Labels = [.. host.Labels],
    };

    /// <summary>Cancel ends the wait at once, during activation too.</summary>
    // NOTE: a plugin that ignores its token carries on with nothing showing it, as the trust model says. The runtime could keep the entry as "stopping" until the work really ends.
    async Task UseAsync<T>(string pluginId, string what, string title, Func<PluginActivation, T?> find, Func<T, CancellationToken, Task> call) where T : class
    {
        var run = Runs.Begin(NameOf(pluginId), title);
        try
        {
            var activation = await Runtime.ActivateAsync(pluginId, run.Token);
            if (!activation.Succeeded)
            {
                Report(pluginId, activation.Fault!);
                return;
            }
            if (find(activation) is not { } handler)
            {
                Report(pluginId, $"{what} is declared in {PluginManifest.FileName} but was not registered.");
                return;
            }
            var result = await Runtime.InvokeAsync(pluginId, what, HandlerBudget, ct => call(handler, ct), run.Token);
            if (result is { Succeeded: false, Status: not PluginCallStatus.Canceled }) Report(pluginId, result.Error!);
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
        {
            // Cancelled while activating: the user asked, so there is nothing to report.
        }
        finally { Runs.End(run); }
    }

    /// <summary>A plugin failure, as a message that doesn't block anything. Any thread.</summary>
    public void Report(string pluginId, string message) => Ui.Post(() => Ui.Notify(NameOf(pluginId), message, UiNotice.Error));

    /// <summary>Tells the user what startup found. Any thread; the window is open by now.</summary>
    public void ReportStartup()
    {
        if (Startup.SafeMode) Ui.Post(() => Ui.Notify("Plugins are off", "Safe mode: none will run in this session. Manage them in Tools > Extensions.", UiNotice.Info));
        foreach (var id in Startup.CrashedPlugins) Report(id, "The app stopped while this plugin was activating, so it was disabled. Enable it in Tools > Extensions to try again.");
        foreach (var problem in Startup.Problems) Ui.Post(() => Ui.Notify("Plugins", problem, UiNotice.Warning));
        foreach (var entry in Startup.Entries)
            if (entry.Development is { } development)
                Ui.Post(() =>
                {
                    if (entry.State == PluginState.Enabled) Ui.Notify("Development plugin loaded", $"{entry.Manifest?.Name} {entry.Version} from {development.SourceFolder}", UiNotice.Warning);
                    else Ui.Notify("Development plugin not loaded", $"{development.SourceFolder}: {entry.Errors.FirstOrDefault()} See Tools > Extensions.", UiNotice.Error);
                });
    }
}
