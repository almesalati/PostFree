using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

/// <summary>
/// Opt-in timing harness (<c>--perf</c>): appends Stopwatch timings to %AppData%/PostFree/perf.log.
/// <c>--perf-auto</c> also runs a scripted scenario once the first workspace is interactive, then exits.
/// The UI-thread watchdog (DEBUG builds, or <c>--perf</c>) logs every stall over <see cref="StallMs"/> with the last command.
/// </summary>
public static class Perf
{
    // POSTFREE_PERF_LOG redirects the log, so concurrent measurement runs don't interleave.
    static readonly string LogPath = Environment.GetEnvironmentVariable("POSTFREE_PERF_LOG") ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Ui.AppDataFolder, "perf.log");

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
        Application.Current.DispatcherUnhandledException += (_, e) => Write("--- crash: " + e.Exception);
    }

    public static long Now => Stopwatch.GetTimestamp();

    public static void Log(string what, long startTimestamp) => Log(what, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    public static void Log(string what, double ms)
    {
        if (Enabled) Write($"{what,-44} {ms.ToString("0.0", CultureInfo.InvariantCulture),9} ms");
    }

    static double SinceProcessStart => (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;

    /// <summary>
    /// Completes (and logs, unless <paramref name="what"/> is null) once the UI has laid out and rendered the result:
    /// the next composition frame, then ContextIdle. ContextIdle alone can run before a throttled render tick.
    /// </summary>
    public static Task Rendered(string? what, long startTimestamp)
    {
        if (!Enabled) return Task.CompletedTask;
        var dispatcher = Dispatcher.CurrentDispatcher;
        var done = new TaskCompletionSource();
        EventHandler? onFrame = null;
        onFrame = (_, _) =>
        {
            CompositionTarget.Rendering -= onFrame;
            dispatcher.InvokeAsync(() =>
            {
                if (what is not null) Log(what, startTimestamp);
                done.SetResult();
            }, DispatcherPriority.ContextIdle);
        };
        // Hook the frame only after the work that triggered the measurement has been dispatched.
        dispatcher.InvokeAsync(() => CompositionTarget.Rendering += onFrame, DispatcherPriority.ContextIdle);
        return done.Task;
    }

    /// <summary>
    /// Logs once the change is on screen: the work it queued at Loaded priority and above (bindings, layout, Loaded handlers)
    /// has run, then the next composition frame has rendered. <see cref="Rendered"/> also waits for Background and idle work,
    /// which the user doesn't see and which any queued input or animation frame delays.
    /// </summary>
    public static void Frame(string what, long startTimestamp)
    {
        if (!Enabled) return;
        var dispatcher = Dispatcher.CurrentDispatcher;
        EventHandler? onFrame = null;
        onFrame = (_, _) =>
        {
            CompositionTarget.Rendering -= onFrame;
            dispatcher.InvokeAsync(() => Log(what, startTimestamp), DispatcherPriority.Render); // after this frame's layout and render
        };
        dispatcher.InvokeAsync(() => CompositionTarget.Rendering += onFrame, DispatcherPriority.Loaded);
    }

    public static void OnWindowShown()
    {
        _windowShown = Now;
        Log("process start → window shown", SinceProcessStart);
    }

    /// <summary>Called when a workspace is loaded and bound; only the first one counts.</summary>
    public static async Task OnWorkspaceInteractiveAsync(MainViewModel main)
    {
        if (!Enabled || _interactive) return;
        _interactive = true;
        if (_windowShown == 0) await Rendered("workspace interactive (before window shown)", Now);
        else await Rendered("window shown → workspace interactive", _windowShown);
        Log("process start → workspace interactive", SinceProcessStart);
        if (!Auto) return;
        try { await RunScenarioAsync(main); }
        catch (Exception ex)
        {
            Write("--- scenario failed: " + ex);
            Application.Current.MainWindow?.Close();
        }
    }

    /// <summary>
    /// Expand the whole tree, search, open 10 request tabs, switch between them, then send the request named "big" (if any).
    /// Each step is recorded as the current command, so the watchdog attributes its stalls; the worst per step is logged at the end.
    /// </summary>
    static async Task RunScenarioAsync(MainViewModel main)
    {
        if (main.Workspace is not { } ws) { Application.Current.Shutdown(); return; }
        await Task.Delay(500);

        Command("scenario: expand all");
        var t = Now;
        foreach (var node in ws.Roots.ToList()) Expand(node);
        await Rendered("scenario: tree expand all", t);
        Log("realized tree rows (count, not ms)", (double)CountRows(Application.Current.MainWindow!));

        Command("scenario: search");
        ws.SearchText = "Request 17";
        await Task.Delay(400); // past any debounce
        await Rendered(null, Now);
        ws.SearchText = "";
        await Task.Delay(400);
        await Rendered(null, Now);

        Command("scenario: open tabs");
        foreach (var r in ws.Workspace.AllItems().OfType<RequestItem>().Where(r => r.Name != "big").Take(10).ToList())
        {
            ws.Open(r);
            await Rendered(null, Now);
        }
        Command("scenario: tab switch");
        for (var i = 0; i < 20; i++)
        {
            ws.SelectedTab = ws.Tabs[ws.Tabs.Count - 1 - i % Math.Min(6, ws.Tabs.Count)]; // within the keep-alive window, like switching among a few working tabs
            await Rendered(null, Now);
        }
        if (ws.Workspace.AllItems().OfType<RequestItem>().FirstOrDefault(r => r.Name == "big") is { } big)
        {
            Command("scenario: 10 MB response");
            ws.Open(big);
            await Rendered(null, Now);
            var tab = (RequestTabViewModel)ws.SelectedTab!;
            t = Now;
            await tab.SendCommand.ExecuteAsync(null);
            await Rendered("scenario: send big → rendered", t);
            await Task.Delay(300);
            ws.SelectedTab = ws.Tabs[0];
            await Rendered(null, Now);
            t = Now;
            ws.SelectedTab = tab;
            await Rendered("scenario: switch back to big tab", t);
        }
        await Task.Delay(500); // let the watchdog report the last step
        foreach (var (step, ms) in WorstStalls.OrderBy(s => s.Key, StringComparer.Ordinal)) Log("worst stall: " + step, ms);
        Write("--- scenario done");
        Application.Current.MainWindow?.Close();

        static int CountRows(DependencyObject d)
        {
            var n = d is TreeViewItem or ListBoxItem ? 1 : 0;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) n += CountRows(VisualTreeHelper.GetChild(d, i));
            return n;
        }

        static void Expand(TreeNodeViewModel node)
        {
            node.IsExpanded = true;
            foreach (var c in node.Children.ToList()) Expand(c);
        }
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
    /// Starts the watchdog on the application's dispatcher (idempotent; <see cref="Init"/> calls it in DEBUG builds and with --perf).
    /// Button, menu, key-gesture and double-click input is recorded as the last command.
    /// </summary>
    public static void StartWatchdog()
    {
        if (Interlocked.Exchange(ref _watching, 1) == 1) return;
        RecordInput();
        StartWatchdog(Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher, LogStall);
    }

    /// <summary>
    /// A background thread posts a no-op to <paramref name="dispatcher"/> every 100 ms at Input priority (so it waits behind
    /// everything that would delay input) and reports each wait over <paramref name="thresholdMs"/> to <paramref name="onStall"/>
    /// (on the watchdog thread), until the dispatcher shuts down.
    /// </summary>
    public static void StartWatchdog(Dispatcher dispatcher, Action<double> onStall, double thresholdMs = StallMs) =>
        new Thread(() =>
        {
            while (!dispatcher.HasShutdownStarted)
            {
                var posted = Now;
                var op = dispatcher.BeginInvoke(DispatcherPriority.Input, static () => { });
                if (op.Wait() != DispatcherOperationStatus.Completed) return; // aborted: the dispatcher shut down
                var ms = Stopwatch.GetElapsedTime(posted).TotalMilliseconds;
                if (ms > thresholdMs) onStall(ms);
                Thread.Sleep(ProbeInterval);
            }
        })
        { IsBackground = true, Name = "UI watchdog" }.Start();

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
        EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent, new RoutedEventHandler((s, _) => Command("click " + Describe(s))), true);
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.ClickEvent, new RoutedEventHandler((s, _) => Command("menu " + Describe(s))), true);
        EventManager.RegisterClassHandler(typeof(Control), Control.MouseDoubleClickEvent, new MouseButtonEventHandler((s, _) => Command("double-click " + Describe(s))), true);
        EventManager.RegisterClassHandler(typeof(Window), Keyboard.PreviewKeyDownEvent, new KeyEventHandler((_, e) =>
        {
            var modifiers = Keyboard.Modifiers;
            if (modifiers != ModifierKeys.None || e.Key is Key.Enter or Key.Delete or (>= Key.F1 and <= Key.F12))
                Command($"key {(modifiers == ModifierKeys.None ? "" : modifiers + "+")}{(e.Key == Key.System ? e.SystemKey : e.Key)}");
        }), true);
    }

    /// <summary>The bound command's path (e.g. "SendCommand"), else the element's name, text or type.</summary>
    static string Describe(object sender) => sender switch
    {
        MenuItem m when BindingOperations.GetBindingExpression(m, MenuItem.CommandProperty) is { } b => b.ParentBinding.Path.Path,
        ButtonBase btn when BindingOperations.GetBindingExpression(btn, ButtonBase.CommandProperty) is { } b => b.ParentBinding.Path.Path,
        FrameworkElement { Name.Length: > 0 } e => e.Name,
        HeaderedItemsControl { Header: string header } => header,
        ContentControl { Content: string text } => text,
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
