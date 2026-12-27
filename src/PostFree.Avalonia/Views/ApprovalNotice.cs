using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PostFree.Desktop.Views;

/// <summary>
/// A question in the corner of the screen, above every app: the user sees and answers it without going to PostFree, even when it is
/// minimized. It never takes the focus, so typing elsewhere can't answer it. <see cref="Answer"/> is the choice clicked, the refusal included; null when it was only closed.
/// </summary>
// NOTE: a Wayland compositor decides itself where a window goes and whether it stays on top; use the desktop portal's notifications there if that hides it.
public sealed class ApprovalNotice : Window
{
    const double Gap = 16;
    /// <summary>It can appear under a click meant for another window: the choices that allow something wait this long.</summary>
    internal static readonly TimeSpan ArmDelay = TimeSpan.FromMilliseconds(700);

    public string? Answer { get; private set; }

    public ApprovalNotice(string title, string message, IReadOnlyList<string> allow, string refuse)
    {
        Title = "PostFree: " + title;
        (Topmost, ShowActivated, CanResize) = (true, false, false);
        WindowDecorations = WindowDecorations.BorderOnly;
        WindowStartupLocation = WindowStartupLocation.Manual;
        (Width, MaxHeight, SizeToContent) = (420, 480, SizeToContent.Height);
        this.Bind(BackgroundProperty, this.GetResourceObservable("SolidBackgroundFillColorBaseBrush"));

        var logo = new Image { Width = 16, Height = 16 };
        logo.Bind(Image.SourceProperty, logo.GetResourceObservable("LogoImage"));
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0, 0, 0, 8),
            Children = { logo, new TextBlock { Text = "PostFree · MCP server", Theme = AppThemes.Get("CaptionTextTheme"), VerticalAlignment = VerticalAlignment.Center } },
        };
        var heading = new TextBlock { Text = title, Theme = AppThemes.Get("BodyStrongTextTheme"), TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 4) };

        // One below the other: a choice can name several hosts.
        var buttons = new StackPanel { Spacing = 8, Margin = new(0, 12, 0, 0) };
        List<Button> allowing = [];
        foreach (var choice in allow)
        {
            var button = Choice(choice);
            button.IsEnabled = false;
            if (allow.Count == 1) button.Theme = AppThemes.Get("DangerButtonTheme");
            allowing.Add(button);
        }
        Choice(refuse);

        DockPanel.SetDock(header, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(heading, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Bottom);
        Content = new DockPanel
        {
            Margin = new(16),
            Children = { header, heading, buttons, new ScrollViewer { Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap } } },
        };

        Opened += (_, _) =>
        {
            Place();
            DispatcherTimer.RunOnce(() => allowing.ForEach(b => b.IsEnabled = true), ArmDelay);
        };
        SizeChanged += (_, _) => Place();

        Button Choice(string label)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) =>
            {
                Answer = label;
                Close();
            };
            buttons.Children.Add(button);
            return button;
        }
    }

    Window? _near;

    /// <summary>Puts it in the corner of the screen <paramref name="window"/> is on, in front of it.</summary>
    internal void ShowOn(Window window)
    {
        _near = window;
        Place();
        (Topmost, Topmost) = (false, true); // some window managers put the window just activated above it
    }

    void Place()
    {
        if (((_near is null ? null : Screens.ScreenFromWindow(_near)) ?? Screens.Primary ?? Screens.All.FirstOrDefault()) is not { } screen) return;
        var (area, size) = (screen.WorkingArea, PixelSize.FromSize(FrameSize ?? ClientSize, screen.Scaling));
        var gap = (int)(Gap * screen.Scaling);
        Position = new(area.Right - size.Width - gap, area.Bottom - size.Height - gap);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape) Close();
    }
}
