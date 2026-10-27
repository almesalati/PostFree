using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.Input;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Desktop.Views;

namespace PostFree.Desktop;

// NOTE: shell skeleton with a local command list. Planned bindings once the view-models are linked: the constructor takes
// MainViewModel and AppSettings, sets DataContext = MainViewModel, builds the menu, toolbar and key bindings from
// MainViewModel.Commands / ShortcutCommands (ShellCommand), binds Title to the workspace name, StatusText's row becomes
// ShellStatusBar and the toolbar row ShellToolbar, restores window placement, and asks ConfirmCloseAsync before closing with
// unsaved drafts. Zoom wraps the content grid in a LayoutTransformControl bound to MainViewModel.Zoom.
public partial class MainWindow : Window
{
    readonly IReadOnlyList<MenuCommand> _commands;
    DockShell? _dock;
    bool _layoutSaved;

    public MainWindow()
    {
        InitializeComponent();
        _commands = CreateCommands();
        if (OperatingSystem.IsMacOS())
        {
            TitleBarContent.Margin = new(78, 0, 0, 0); // keep the traffic lights' inset free
            MenuBar.IsVisible = false;
            NativeMenu.SetMenu(this, ShellMenu.BuildNative(_commands));
        }
        else ShellMenu.Populate(MenuBar, _commands);
        ShellMenu.Bind(this, _commands);
        foreach (var c in _commands.Where(c => c is { Icon: not null, Command: not null }))
        {
            var button = new Button { Classes = { "iconButton", "tool" }, Content = new SymbolIcon { Symbol = c.Icon!.Value, FontSize = 16 }, Command = c.Command, CommandParameter = c.Parameter };
            ToolTip.SetTip(button, c.Tip);
            ToolbarItems.Children.Add(button);
        }
        Opened += async (_, _) => await BuildOutAsync();
        Closing += async (_, e) =>
        {
            if (_layoutSaved || _dock is null) return;
            // Save off the UI thread, then close for real.
            e.Cancel = true;
            await _dock.SaveLayoutAsync();
            _layoutSaved = true;
            Close();
        };
    }

    /// <summary>The dock shell after the first frame, so the window shows at once; its saved layout is read on the pool.</summary>
    async Task BuildOutAsync()
    {
        var t = Perf.Now;
        await Ui.YieldAsync();
        var dock = new DockShell();
        await dock.RestoreLayoutAsync();
        DockHost.Content = _dock = dock; // only now: closing saves _dock's layout, which must be the restored one
        Perf.Log("shell built after first frame", t);
    }

    IReadOnlyList<MenuCommand> CreateCommands()
    {
        var panel = new RelayCommand<string>(id => _dock?.TogglePanel(id!));
        var theme = new RelayCommand<string>(name => Ui.ApplyTheme(name!));
        bool IsTheme(ThemeVariant variant) => Application.Current?.RequestedThemeVariant == variant;
        return
        [
            new("File/Exit", new RelayCommand(Close)),
            new("View/Panels/Sidebar", panel, "Ctrl+B", DockShell.SidebarId, Symbol.PanelLeft) { IsChecked = () => _dock?.IsPanelVisible(DockShell.SidebarId) == true },
            new("View/Panels/Console", panel, "", DockShell.ConsoleId, Symbol.WindowConsole) { IsChecked = () => _dock?.IsPanelVisible(DockShell.ConsoleId) == true },
            new("View/Theme/System", theme, "", "System") { IsChecked = () => IsTheme(ThemeVariant.Default) },
            new("View/Theme/Light", theme, "", "Light") { IsChecked = () => IsTheme(ThemeVariant.Light) },
            new("View/Theme/Dark", theme, "", "Dark") { IsChecked = () => IsTheme(ThemeVariant.Dark) },
            new("View/-", null),
            new("View/Reset layout", new RelayCommand(() => _dock?.ResetLayout()), "", null, Symbol.ArrowCounterclockwise),
        ];
    }
}
