using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

/// <summary>
/// Opt-in timing harness (<c>--perf</c>): appends Stopwatch timings to %AppData%/PostFree/perf.log.
/// <c>--perf-auto</c> also runs a scripted scenario once the first workspace is interactive, then exits.
/// </summary>
public static class Perf
{
    static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PostFree", "perf.log");

    static readonly Lock Gate = new();
    static long _windowShown;
    static bool _interactive;

    public static bool Enabled { get; private set; }
    public static bool Auto { get; private set; }

    public static void Init(string[] args)
    {
        Auto = args.Contains("--perf-auto", StringComparer.OrdinalIgnoreCase);
        Enabled = Auto || args.Contains("--perf", StringComparer.OrdinalIgnoreCase);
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
    /// </summary>
    static async Task RunScenarioAsync(MainViewModel main)
    {
        if (main.Workspace is not { } ws) { Application.Current.Shutdown(); return; }
        await Task.Delay(500);

        var t = Now;
        foreach (var node in ws.Roots.ToList()) Expand(node);
        await Rendered("scenario: tree expand all", t);
        Log("realized tree rows (count, not ms)", (double)CountRows(Application.Current.MainWindow!));

        ws.SearchText = "Request 17";
        await Task.Delay(400); // past any debounce
        await Rendered(null, Now);
        ws.SearchText = "";
        await Task.Delay(400);
        await Rendered(null, Now);

        foreach (var r in ws.Workspace.AllItems().OfType<RequestItem>().Where(r => r.Name != "big").Take(10).ToList())
        {
            ws.Open(r);
            await Rendered(null, Now);
        }
        for (var i = 0; i < 20; i++)
        {
            ws.SelectedTab = ws.Tabs[ws.Tabs.Count - 1 - i % Math.Min(6, ws.Tabs.Count)]; // within the keep-alive window, like switching among a few working tabs
            await Rendered(null, Now);
        }
        if (ws.Workspace.AllItems().OfType<RequestItem>().FirstOrDefault(r => r.Name == "big") is { } big)
        {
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
        Write("--- scenario done");
        Application.Current.MainWindow?.Close();

        static int CountRows(DependencyObject d)
        {
            var n = d is System.Windows.Controls.TreeViewItem or System.Windows.Controls.ListBoxItem ? 1 : 0;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) n += CountRows(VisualTreeHelper.GetChild(d, i));
            return n;
        }

        static void Expand(TreeNodeViewModel node)
        {
            node.IsExpanded = true;
            foreach (var c in node.Children.ToList()) Expand(c);
        }
    }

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
