using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using Wpf.Ui.Controls;

namespace PostFree.Desktop;

public partial class App : Application
{
    // Read on the pool while App.xaml's resources parse (the field initializer runs before InitializeComponent).
    readonly Task<AppSettings> _settings = Task.Run(AppSettings.Load);
    ServiceProvider? _services;

    /// <summary>
    /// Up to the first frame in short UI-thread steps, each followed by a yield at Background priority so input and the
    /// watchdog run in between: settings and theme, the composition channel, the window, its first measure, then Show.
    /// The rest of the shell is built after the first frame (<see cref="MainWindow"/>).
    /// </summary>
    protected override async void OnStartup(StartupEventArgs e)
    {
        Perf.Init(e.Args);
        base.OnStartup(e);
        XmlLayoutSerializer.Preload(); // pool work first, so it overlaps the window build
        var settings = await _settings;
        // A plain container: the generic host's configuration, logging and lifetime setup cost startup time and nothing here uses them.
        _services = new ServiceCollection()
            .AddSingleton(settings)
            .AddSingleton<ServerSession>()
            .AddSingleton<MainViewModel>()
            .AddSingleton<MainWindow>()
            .BuildServiceProvider();
        // Theme, palette and density merge once each, before any element exists to re-style.
        MainViewModel.ApplyStartupTheme(settings.Theme);
        Themes.ThemeResources.Initialize(settings);
        SpinOnlyWhileVisible();
        NameButtonsFromToolTips();
        Splits.Settings = settings;
        await Dispatcher.Yield(DispatcherPriority.Background);
        ConnectComposition();
        await Dispatcher.Yield(DispatcherPriority.Background);
        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;
        await Dispatcher.Yield(DispatcherPriority.Background);
        // Templates, first text and icon font: measured ahead so Show's own step is mostly the native window and its chrome.
        ((UIElement)window.Content).Measure(new Size(window.Width, window.Height));
        await Dispatcher.Yield(DispatcherPriority.Background);
        window.Show();
    }

    /// <summary>
    /// The first change to any visual tree connects this thread to WPF's render thread and waits for it to start (~90 ms).
    /// Done here as its own step, so the window's construction step doesn't carry it.
    /// NOTE: relies on WPF connecting lazily on the first visual-tree change; should that move, this step is a cheap no-op and
    /// the wait returns to the window step (check: the window step's time in the --perf stall log).
    /// </summary>
    static void ConnectComposition() => new ContainerVisual().Children.Add(new DrawingVisual());

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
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

    /// <summary>
    /// Icon-only buttons have no text for UI Automation, so screen readers announced them as just "button". A button's text tooltip
    /// becomes its accessible name, unless a name was set explicitly; it follows the tooltip when that changes.
    /// </summary>
    static void NameButtonsFromToolTips()
    {
        FrameworkElement.ToolTipProperty.OverrideMetadata(typeof(ButtonBase), new FrameworkPropertyMetadata((d, e) =>
        {
            var name = AutomationProperties.GetName(d);
            if (e.NewValue is string tip && (string.IsNullOrEmpty(name) || name == e.OldValue as string)) AutomationProperties.SetName(d, tip);
        }));
        // WPF-UI's caption buttons carry neither text nor a tooltip.
        EventManager.RegisterClassHandler(typeof(TitleBar), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => NameCaptionButtons((DependencyObject)s)));
    }

    static void NameCaptionButtons(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ButtonBase && string.IsNullOrEmpty(AutomationProperties.GetName(child)) &&
                AutomationProperties.GetAutomationId(child) is { } id && id.StartsWith("TitleBar", StringComparison.Ordinal) && id.EndsWith("Button", StringComparison.Ordinal))
                AutomationProperties.SetName(child, id["TitleBar".Length..^"Button".Length]); // Minimize, Maximize, Close, Help
            else NameCaptionButtons(child);
        }
    }

    static void Sync(ProgressRing ring, bool wanted)
    {
        var spin = wanted && ring.IsVisible;
        if (!spin && ring.Template is { } template)
            foreach (var begin in template.Triggers.OfType<EventTrigger>().SelectMany(t => t.Actions).OfType<BeginStoryboard>())
                begin.Storyboard?.Remove(ring); // the template swap below would leave its clock behind on the ring
        ring.SetCurrentValue(ProgressRing.IsIndeterminateProperty, spin);
    }
}
