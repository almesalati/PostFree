using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using Wpf.Ui.Controls;

namespace PostFree.Desktop;

public partial class App : Application
{
    // A plain container: the generic host's configuration, logging and lifetime setup cost startup time and nothing here uses them.
    readonly ServiceProvider _services = new ServiceCollection()
        .AddSingleton(_ => AppSettings.Load())
        .AddSingleton<ServerSession>()
        .AddSingleton<MainViewModel>()
        .AddSingleton<MainWindow>()
        .BuildServiceProvider();

    protected override void OnStartup(StartupEventArgs e)
    {
        Perf.Init(e.Args);
        base.OnStartup(e);
        XmlLayoutSerializer.Preload(); // pool work first, so it overlaps the window build
        var settings = _services.GetRequiredService<AppSettings>();
        // Theme, palette and density merge once each, before any element exists to re-style.
        MainViewModel.ApplyStartupTheme(settings.Theme);
        Themes.ThemeResources.Initialize(settings);
        SpinOnlyWhileVisible();
        Splits.Settings = settings;
        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services.Dispose();
        base.OnExit(e);
    }

    static readonly ConditionalWeakTable<ProgressRing, StrongBox<bool>> Indeterminate = [];

    /// <summary>
    /// WPF-UI's indeterminate ProgressRing begins a forever storyboard whenever its template's Arc loads, even while hidden, and only
    /// pauses it on a visible → hidden change. Any live clock, paused or not, keeps WPF rendering every frame, which starves Input
    /// and Background dispatcher work: the hidden send overlay of every kept-alive tab made each tab switch wait 100-500 ms.
    /// So a ring is indeterminate only while visible: a hidden one drops its storyboard and gets the static template.
    /// NOTE: works around WPF-UI 4.3's template; drop it once the ring stops spinning while hidden (check: no frames while idle).
    /// </summary>
    static void SpinOnlyWhileVisible() =>
        // The ring itself only sees Loaded when something else subscribed; the template's Arc always does (its storyboard trigger).
        EventManager.RegisterClassHandler(typeof(Arc), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (((Arc)s).TemplatedParent is not ProgressRing ring) return;
            if (!Indeterminate.TryGetValue(ring, out var wanted))
            {
                Indeterminate.Add(ring, wanted = new(ring.IsIndeterminate));
                ring.IsVisibleChanged += (_, _) => Sync(ring, wanted.Value);
            }
            // After the template's own Loaded trigger has begun the storyboard.
            ring.Dispatcher.InvokeAsync(() => Sync(ring, wanted.Value), DispatcherPriority.Loaded);
        }));

    static void Sync(ProgressRing ring, bool wanted)
    {
        var spin = wanted && ring.IsVisible;
        if (!spin && ring.Template is { } template)
            foreach (var begin in template.Triggers.OfType<EventTrigger>().SelectMany(t => t.Actions).OfType<BeginStoryboard>())
                begin.Storyboard?.Remove(ring); // the template swap below would leave its clock behind on the ring
        ring.SetCurrentValue(ProgressRing.IsIndeterminateProperty, spin);
    }
}
