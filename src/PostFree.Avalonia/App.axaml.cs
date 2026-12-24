using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

public partial class App : Application
{
    // Read on the pool while App.axaml's resources load.
    readonly Task<AppSettings> _settings = Task.Run(AppSettings.Load);

    // Avalonia copies TransparencyBackgroundFallback into the window template only when the transparency level changes, so a
    // theme switch at runtime kept the old theme's base colour behind every window without Mica (Linux, Windows 10, headless).
    static App()
    {
        TopLevel.TransparencyBackgroundFallbackProperty.Changed.AddClassHandler<TopLevel>((top, _) =>
        {
            if (top.ActualTransparencyLevel == WindowTransparencyLevel.None
                && top.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PART_TransparencyFallback") is { } fallback)
                fallback.Background = top.TransparencyBackgroundFallback;
        });
        // Windows are transparent for Mica/Acrylic. Elsewhere (Linux) the drawn decorations make the X11 window itself
        // transparent, so the fallback never shows and the desktop shows through: use the solid base colour instead.
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            Window.BackgroundProperty.Changed.AddClassHandler<Window>((w, e) =>
            {
                if (e.NewValue is ISolidColorBrush { Color.A: 0 })
                    w.Bind(Window.BackgroundProperty, w.GetResourceObservable("SolidBackgroundFillColorBaseBrush"));
            });
        // A context menu opens at the pointer, and Avalonia never resizes a popup placed at the pointer once it is shown. The
        // menu's first layout pass is short: its items' shared columns (icon, keys, submenu chevron) settle only in the pass after
        // it, so every menu was cut off on the right (keys at its edge, chevrons gone) and its submenus opened that far past it.
        // Settle the layout as it opens and place it again: the same pointer, now at its full size.
        MenuBase.OpenedEvent.AddClassHandler<ContextMenu>((menu, _) =>
        {
            if (menu.Parent is not Popup { Placement: PlacementMode.Pointer, PlacementTarget: { } target } popup
                || TopLevel.GetTopLevel(menu) is not PopupRoot root) return;
            root.UpdateLayout(); // the pass that settles the shared columns (next frame's work, done now)
            // NOTE: placed again once, as it opens; a menu whose entries change while it is open keeps its size. Upgrade path: the
            // same on SizeChanged, with the pointer position of the opening input (Avalonia's own is internal).
            popup.PlacementRect = popup.PlacementRect is null ? new Rect(target.Bounds.Size) : null; // unused at the pointer: only places it
        });
    }

    public override void Initialize()
    {
        // The UI thread outranks the pool and other processes, so a saturated CPU doesn't queue it behind them: an import's thousands
        // of new files keep the antivirus busy on every core, which left input waiting 300-700 ms at Normal (under 60 ms here).
        // It only ever runs short steps, so it can't starve the threads it outranks.
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
        AvaloniaXamlLoader.Load(this);
        // The bundled JetBrains Mono NL with the OS UI font behind it; Preferences → Interface font replaces it (Ui.ApplyPreferences).
        Resources["ContentControlThemeFontFamily"] = Fonts.Family("", ligatures: false);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // NOTE: dev-only gallery: --theme-gallery [folder] shows every style class (and with a folder saves screenshots and exits).
            if (Array.IndexOf(desktop.Args ?? [], "--theme-gallery") is var g and >= 0)
                desktop.MainWindow = new Themes.ThemeGallery(desktop.Args!.ElementAtOrDefault(g + 1));
            else StartAsync(desktop);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Settings (read on the pool), then theme and density before any element exists to re-style, then the view-model and the window.
    /// The window builds the rest of the shell and opens the last workspace after its first frame.
    /// </summary>
    // async void: a startup failure surfaces as an unhandled exception (and in the --perf log) instead of a silent no-window.
    async void StartAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // Off the UI thread and not awaited here: the window's build-out awaits it after the first frame, before any plugin UI.
        PluginService.BeginStartup(Path.Combine(Program.AppDataPath, "plugins"), desktop.Args ?? []);
        var settings = await _settings;
        AppSettings.Current = settings;
        Ui.ApplyTheme(settings.Theme);
        if (settings.Density != Density.Compact) Ui.SetDensity(settings.Density);
        Ui.ApplyPreferences(settings.Preferences);
        WorkspaceViewModel.RegisterServerActions();
        HostsViewModel.RegisterRemoteDesktop();
        var main = new MainViewModel(settings, new ServerSession(settings));
        PluginHostBridge.Instance.Main = main;
        var window = new MainWindow(main, settings);
        window.Opened += (_, _) => Perf.OnWindowShown();
        desktop.MainWindow = window;
        window.Show();
        if (!settings.Preferences.McpEnabled) return;
        await PluginService.Ready; // plugins can add tools
        Mcp.Apply(main, settings);
    }
}
