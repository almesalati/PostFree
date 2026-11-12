using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Runs a test body on the Avalonia UI thread of a headless app (what the view-models expect).
/// Named and shaped like the WPF tests' <c>Sta</c> so shared test bodies can be linked in unchanged.
/// </summary>
static class Sta
{
    // Default isolation (PerTest): every Run gets a fresh App and dispatcher, as the WPF runner gets a fresh thread.
    static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.StartNew(typeof(Sta));

    /// <summary>The real App (themes, resources) on the headless platform, rendering through Skia.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().UseHeadless(HeadlessOptions.Current).WithInterFont();

    public static Task Run(Func<Task> body) => Session.Dispatch(async () => { await body(); return true; }, CancellationToken.None);

    /// <summary>Lets queued dispatcher work (bindings, posted continuations, layout) run.</summary>
    public static async Task Idle(int ms = 0)
    {
        Dispatcher.UIThread.RunJobs();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (ms > 0) await Task.Delay(ms);
    }
}

/// <summary>
/// The headless platform's options, read as popups open. Popups are drawn into their window unless a test clears
/// <c>OverlayPopups</c> (restore it after): then each is a top level of its own, placed by Avalonia's popup positioner as on a
/// desktop. Not a member of <see cref="Sta"/>: the session thread reads it while Sta's static constructor waits for that thread.
/// </summary>
static class HeadlessOptions
{
    public static readonly AvaloniaHeadlessPlatformOptions Current = new() { UseHeadlessDrawing = false };
}
