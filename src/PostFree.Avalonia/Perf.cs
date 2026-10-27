using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data;
using Avalonia.Data.Core;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace PostFree.Desktop;

/// <summary>
/// Opt-in timing harness (<c>--perf</c>): appends Stopwatch timings to ApplicationData/PostFree.Avalonia/perf.log, in the WPF app's
/// format so the numbers compare line by line. The UI-thread watchdog (DEBUG builds, or <c>--perf</c>) logs every stall over
/// <see cref="StallMs"/> with the last command.
/// </summary>
public static class Perf
{
    // POSTFREE_PERF_LOG redirects the log, so concurrent measurement runs don't interleave.
    static readonly string LogPath = Environment.GetEnvironmentVariable("POSTFREE_PERF_LOG") ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Program.AppDataFolder, "perf.log");

    static readonly Lock Gate = new();
    static long _windowShown;
    static bool _interactive;

    public static bool Enabled { get; private set; }
    public static bool Auto { get; private set; }

    public static void Init(string[] args)
    {
        Auto = args.Contains("--perf-auto", StringComparer.OrdinalIgnoreCase);
        Enabled = Auto || args.Contains("--perf", StringComparer.OrdinalIgnoreCase);
        Command("startup / open workspace");
#if DEBUG
        StartWatchdog();
#else
        if (Enabled) StartWatchdog();
#endif
        if (!Enabled) return;
        Write($"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss} run");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write("--- crash: " + e.ExceptionObject);
        Dispatcher.UIThread.UnhandledException += (_, e) => Write("--- crash: " + e.Exception);
    }

    public static long Now => Stopwatch.GetTimestamp();

    public static void Log(string what, long startTimestamp) => Log(what, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    public static void Log(string what, double ms)
    {
        if (Enabled) Write($"{what,-44} {ms.ToString("0.0", CultureInfo.InvariantCulture),9} ms");
    }

    static double SinceProcessStart => (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;

    static TopLevel? MainWindow => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    /// <summary>Runs <paramref name="action"/> in the next animation frame (before that frame's layout and render), or now without a window.</summary>
    static void OnNextFrame(Action action)
    {
        if (MainWindow is { } top) top.RequestAnimationFrame(_ => action());
        else action();
    }

    /// <summary>
    /// Completes (and logs, unless <paramref name="what"/> is null) once the UI has laid out and rendered the result:
    /// the next frame, then ContextIdle. ContextIdle alone can run before a throttled render tick.
    /// </summary>
    public static Task Rendered(string? what, long startTimestamp)
    {
        if (!Enabled) return Task.CompletedTask;
        var done = new TaskCompletionSource();
        // Hook the frame only after the work that triggered the measurement has been dispatched.
        Dispatcher.UIThread.Post(() => OnNextFrame(() => Dispatcher.UIThread.Post(() =>
        {
            if (what is not null) Log(what, startTimestamp);
            done.SetResult();
        }, DispatcherPriority.ContextIdle)), DispatcherPriority.ContextIdle);
        return done.Task;
    }

    /// <summary>
    /// Logs once the change is on screen: the work it queued at Loaded priority and above (bindings, layout, Loaded handlers)
    /// has run, then the next frame has rendered. <see cref="Rendered"/> also waits for Background and idle work,
    /// which the user doesn't see and which any queued input or animation frame delays.
    /// </summary>
    public static void Frame(string what, long startTimestamp)
    {
        if (!Enabled) return;
        Dispatcher.UIThread.Post(() => OnNextFrame(() =>
            Dispatcher.UIThread.Post(() => Log(what, startTimestamp), DispatcherPriority.Render)), // after this frame's layout and render
            DispatcherPriority.Loaded);
    }

    public static void OnWindowShown()
    {
        _windowShown = Now;
        Log("process start → window shown", SinceProcessStart);
    }

    /// <summary>Called when a workspace is loaded and bound; only the first one counts.</summary>
    // NOTE: takes object, and --perf-auto runs no scenario yet: the view-models are not linked into this app until the next wave.
    // Then the parameter becomes MainViewModel and RunScenarioAsync is ported from the WPF Perf (row count via the visual tree).
    public static async Task OnWorkspaceInteractiveAsync(object main)
    {
        if (!Enabled || _interactive) return;
        _interactive = true;
        if (_windowShown == 0) await Rendered("workspace interactive (before window shown)", Now);
        else await Rendered("window shown → workspace interactive", _windowShown);
        Log("process start → workspace interactive", SinceProcessStart);
        if (!Auto) return;
        Write("--- scenario not available in this build");
        Ui.CloseMainWindow();
    }

    // ---- UI-thread watchdog ----

    public const double StallMs = 200;
    static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(100);
    static readonly ConcurrentDictionary<string, double> WorstStalls = new();

    sealed record LastCommand(string Name, long At);
    static volatile LastCommand? _lastCommand;
    static int _watching;

    /// <summary>Records the user action now running (one small allocation), so a stall can name its likely cause.</summary>
    public static void Command(string name) => _lastCommand = new(name, Now);

    /// <summary>
    /// Starts the watchdog on the UI dispatcher (idempotent; <see cref="Init"/> calls it in DEBUG builds and with --perf).
    /// Button, menu, key-gesture and double-click input is recorded as the last command.
    /// </summary>
    public static void StartWatchdog()
    {
        if (Interlocked.Exchange(ref _watching, 1) == 1) return;
        RecordInput();
        StartWatchdog(Dispatcher.UIThread, LogStall);
    }

    /// <summary>
    /// A background thread posts a no-op to <paramref name="dispatcher"/> every 100 ms at Input priority (so it waits behind
    /// everything that would delay input) and reports each wait over <paramref name="thresholdMs"/> to <paramref name="onStall"/>
    /// (on the watchdog thread), until the dispatcher shuts down.
    /// </summary>
    public static void StartWatchdog(Dispatcher dispatcher, Action<double> onStall, double thresholdMs = StallMs)
    {
        var shutdown = new CancellationTokenSource();
        dispatcher.ShutdownStarted += (_, _) => shutdown.Cancel();
        new Thread(() =>
        {
            // Not disposed: a probe still queued at shutdown may set it afterwards.
            var reached = new ManualResetEventSlim();
            while (!shutdown.IsCancellationRequested)
            {
                reached.Reset();
                var posted = Now;
                dispatcher.Post(reached.Set, DispatcherPriority.Input);
                try { reached.Wait(shutdown.Token); }
                catch (OperationCanceledException) { return; } // the dispatcher shut down
                var ms = Stopwatch.GetElapsedTime(posted).TotalMilliseconds;
                if (ms > thresholdMs) onStall(ms);
                Thread.Sleep(ProbeInterval);
            }
        })
        { IsBackground = true, Name = "UI watchdog" }.Start();
    }

    static void LogStall(double ms)
    {
        var last = _lastCommand;
        var name = last?.Name ?? "(none)";
        WorstStalls.AddOrUpdate(name, ms, (_, worst) => Math.Max(worst, ms));
        var ago = last is null ? "" : string.Create(CultureInfo.InvariantCulture, $" ({Stopwatch.GetElapsedTime(last.At).TotalSeconds:0.0}s ago)");
        Write(string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} UI stall {ms,7:0} ms, last command: {name}{ago}"));
    }

    /// <summary>Class handlers see every click, key gesture and double-click without touching any view.</summary>
    static void RecordInput()
    {
        Button.ClickEvent.AddClassHandler<Button>((s, _) => Command("click " + Describe(s)), handledEventsToo: true);
        MenuItem.ClickEvent.AddClassHandler<MenuItem>((s, _) => Command("menu " + Describe(s)), handledEventsToo: true);
        InputElement.DoubleTappedEvent.AddClassHandler<Window>((_, e) => Command("double-click " + Describe(e.Source)), handledEventsToo: true);
        InputElement.KeyDownEvent.AddClassHandler<Window>((_, e) =>
        {
            var modifiers = e.KeyModifiers;
            if (modifiers != KeyModifiers.None || e.Key is Key.Enter or Key.Delete or (>= Key.F1 and <= Key.F12))
                Command($"key {(modifiers == KeyModifiers.None ? "" : modifiers + "+")}{e.Key}");
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>The element's name, text, tooltip or type.</summary>
    // NOTE: WPF names the bound command's path ("SendCommand"); Avalonia keeps a binding's description internal. Name icon-only
    // buttons (x:Name or a string ToolTip) so their stalls stay attributable.
    static string Describe(object? sender) => sender switch
    {
        Control { Name.Length: > 0 } c => c.Name!,
        MenuItem { Header: string header } => header,
        ContentControl { Content: string text } => text,
        Control c when ToolTip.GetTip(c) is string tip => tip,
        null => "(none)",
        _ => sender.GetType().Name,
    };

    static void Write(string line)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
            catch (IOException) { /* timing is best effort */ }
        }
    }
}
