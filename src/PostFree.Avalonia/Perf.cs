using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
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
    static PerfLogWriter? _log;
    static long _windowShown;
    static bool _interactive;

    public static bool Enabled { get; private set; }
    public static bool Auto { get; private set; }

    public static void Init(string[] args)
    {
        Auto = args.Contains("--perf-auto", StringComparer.OrdinalIgnoreCase);
        Enabled = Auto || args.Contains("--perf", StringComparer.OrdinalIgnoreCase);
        Command("startup / open workspace");
#if !DEBUG
        if (!Enabled) return; // DEBUG builds always watch (and log stalls)
#endif
        // POSTFREE_PERF_LOG redirects the log, so concurrent measurement runs don't interleave. Read per Init: tests switch it.
        var path = Environment.GetEnvironmentVariable("POSTFREE_PERF_LOG") ?? Path.Combine(Program.AppDataPath, "perf.log");
        if (Interlocked.Exchange(ref _log, new PerfLogWriter(path)) is { } previous) previous.Dispose();
        else AppDomain.CurrentDomain.ProcessExit += (_, _) => _log?.Dispose();
        StartWatchdog();
        if (!Enabled) return;
        Write($"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss} run");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crash(e.ExceptionObject);
        Dispatcher.UIThread.UnhandledException += (_, e) => Crash(e.Exception);
    }

    static void Crash(object exception)
    {
        Write("--- crash: " + exception);
        Flush(); // the process may end right after
    }

    /// <summary>Waits until every line logged so far is in the file (crash, tests).</summary>
    internal static void Flush() => _log?.Flush();

    public static long Now => Stopwatch.GetTimestamp();

    public static void Log(string what, long startTimestamp) => Log(what, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    public static void Log(string what, double ms)
    {
        if (Enabled) Write($"{what,-44} {ms.ToString("0.0", CultureInfo.InvariantCulture),9} ms");
    }

    /// <summary>A line of text in the log, with --perf only.</summary>
    public static void Line(string text)
    {
        if (Enabled) Write(text);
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
    /// (on the watchdog thread), until the dispatcher shuts down. A shorter <paramref name="intervalMs"/> (benchmarks) catches
    /// shorter stalls.
    /// </summary>
    public static void StartWatchdog(Dispatcher dispatcher, Action<double> onStall, double thresholdMs = StallMs, int intervalMs = 100)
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
                Thread.Sleep(intervalMs);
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

    /// <summary>Queues the line; the disk write happens on the log's background task, never on the caller's thread.</summary>
    static void Write(string line) => _log?.Write(line);
}

/// <summary>
/// Appends lines to a file from one background task, in order: callers (the UI thread, the watchdog) only queue the string, so a
/// slow disk (antivirus scanning an import's thousands of new files) never stalls them. The file stays open (shared for readers)
/// and is flushed whenever the queue runs dry, on <see cref="Flush"/> and on <see cref="Dispose"/>.
/// </summary>
sealed class PerfLogWriter : IDisposable
{
    // A string is a line; a TaskCompletionSource is a flush request, completed once everything queued before it is on disk.
    readonly Channel<object> _queue = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
    readonly Task _drain;

    public PerfLogWriter(string path) => _drain = Task.Run(() => DrainAsync(path));

    public void Write(string line) => _queue.Writer.TryWrite(line);

    public void Flush()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_queue.Writer.TryWrite(done)) done.Task.Wait(TimeSpan.FromSeconds(5));
    }

    public void Dispose()
    {
        if (_queue.Writer.TryComplete()) _drain.Wait(TimeSpan.FromSeconds(5));
    }

    async Task DrainAsync(string path)
    {
        StreamWriter? file = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // timing is best effort: lines are dropped
        var reader = _queue.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            try
            {
                while (reader.TryRead(out var item))
                {
                    if (item is string line) file?.WriteLine(line);
                    else
                    {
                        file?.Flush();
                        ((TaskCompletionSource)item).TrySetResult();
                    }
                }
                file?.Flush();
            }
            catch (IOException) { } // a full or vanished disk: the batch is lost (a waiting Flush times out)
        }
        try { file?.Dispose(); }
        catch (IOException) { }
    }
}
