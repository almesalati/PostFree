using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace PostFree.Desktop.Views;

/// <summary>
/// Base of the secondary windows: the main window's chrome (extended client area, 34 px title row with logo and title,
/// backdrop per OS), the shared window styles (<c>ToolWindow.axaml</c>), Esc to close, focus on the control named
/// <c>FirstField</c> when opened, and size/position remembered per window type for the session.
/// </summary>
public class ToolWindow : Window
{
    const double TitleRowHeight = 34;

    // Session only: forgotten when the app exits.
    static readonly Dictionary<Type, (PixelPoint Position, Size Size)> Placements = [];

    /// <summary>Esc closes the window (null dialog result). Off for windows where closing would cancel work.</summary>
    public bool CloseOnEscape { get; set; } = true;

    public ToolWindow()
    {
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = TitleRowHeight;
        TransparencyLevelHint = OperatingSystem.IsWindows() ? [WindowTransparencyLevel.Mica, WindowTransparencyLevel.None]
            : OperatingSystem.IsMacOS() ? [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None]
            : [WindowTransparencyLevel.None];
        Background = Brushes.Transparent;
        Bind(TransparencyBackgroundFallbackProperty, this.GetResourceObservable("SolidBackgroundFillColorBaseBrush"));
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        // Same decorations as the main window: its drawn title text is hidden, the title row below draws logo and title.
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } main })
            WindowDecorationsTheme = main.WindowDecorationsTheme;
        Styles.Add(CreateStyles());
        // A read-only DataGrid marks Esc handled (it has no edit to cancel), so the bubbling OnKeyDown never sees it: catch it on the way down.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || !CloseOnEscape
                || (e.Source as Visual)?.FindAncestorOfType<DataGrid>(includeSelf: true) is not { IsReadOnly: true }) return;
            e.Handled = true;
            Close();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>The window styles (danger button, empty states, …); also used by <see cref="Ui.ConfirmAsync"/>'s dialog.</summary>
    public static StyleInclude CreateStyles() => new(new Uri("avares://PostFree.Avalonia/"))
    {
        Source = new Uri("avares://PostFree.Avalonia/Views/ToolWindow.axaml"),
    };

    DockPanel? _root;

    /// <summary>
    /// When the XAML content is set: put it under the title row and restore this window type's placement. Not OnInitialized: a
    /// window is initialized in its constructor, before InitializeComponent sets Width, Height and Content.
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ContentProperty && change.NewValue is Control body && body != _root) Wrap(body);
    }

    void Wrap(Control body)
    {
        var logo = new Image { VerticalAlignment = VerticalAlignment.Center };
        logo.Bind(Image.SourceProperty, logo.GetResourceObservable("LogoImage"));
        logo.Bind(WidthProperty, logo.GetResourceObservable("IconSize"));
        logo.Bind(HeightProperty, logo.GetResourceObservable("IconSize"));
        var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Classes = { "captionText" } };
        title.Bind(TextBlock.TextProperty, this.GetObservable(TitleProperty));
        var row = new Border
        {
            Height = TitleRowHeight,
            Background = Brushes.Transparent,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                // macOS: keep the traffic lights' inset free.
                Margin = new(OperatingSystem.IsMacOS() ? 78 : 12, 0, 0, 0),
                Children = { logo, title },
            },
        };
        WindowDecorationProperties.SetElementRole(row, WindowDecorationsElementRole.TitleBar);
        DockPanel.SetDock(row, Avalonia.Controls.Dock.Top);
        _root = new DockPanel { Children = { row } };
        Content = _root;
        _root.Children.Add(body);

        if (!Placements.TryGetValue(GetType(), out var placement)) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = placement.Position;
        if (SizeToContent == SizeToContent.Manual)
        {
            Width = placement.Size.Width;
            Height = placement.Size.Height;
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        this.FindControl<Control>("FirstField")?.Focus();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && WindowState == WindowState.Normal) Placements[GetType()] = (Position, ClientSize);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || !CloseOnEscape) return;
        e.Handled = true;
        Close();
    }

    /// <summary>Close / Cancel buttons: closes with a null dialog result.</summary>
    protected void OnCloseClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();
}
