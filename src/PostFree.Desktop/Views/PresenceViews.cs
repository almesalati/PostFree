using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Overlapping initials of teammates viewing <see cref="ItemId"/> (max 3, then "+n"). Built in code and empty when nobody
/// is there, because it sits in virtualized tree rows and tab headers.
/// </summary>
public sealed class PresenceAvatars : StackPanel
{
    public static readonly DependencyProperty ItemIdProperty = DependencyProperty.Register(
        nameof(ItemId), typeof(Guid?), typeof(PresenceAvatars), new(null, (d, _) => ((PresenceAvatars)d).Refresh()));

    IReadOnlyList<Peer> _shown = [];

    public PresenceAvatars()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        Visibility = Visibility.Collapsed;
        Loaded += (_, _) => { RealtimeSession.PresenceUpdated += Refresh; Refresh(); };
        Unloaded += (_, _) => RealtimeSession.PresenceUpdated -= Refresh;
    }

    public Guid? ItemId
    {
        get => (Guid?)GetValue(ItemIdProperty);
        set => SetValue(ItemIdProperty, value);
    }

    void Refresh()
    {
        IReadOnlyList<Peer> viewers = ItemId is { } id && RealtimeSession.Current is { } s ? s.ViewersOf(id) : [];
        if (viewers.SequenceEqual(_shown)) return;
        _shown = viewers;
        Children.Clear();
        Visibility = viewers.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var p in viewers.Take(3)) Children.Add(Avatar(p, 16, first: Children.Count == 0));
        if (viewers.Count > 3)
            Children.Add(new TextBlock { Text = $"+{viewers.Count - 3}", FontSize = 10, Margin = new(3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
    }

    static readonly Dictionary<string, Brush> PeerBrushes = [];

    /// <summary>One frozen brush per peer color.</summary>
    static Brush PeerBrush(string color)
    {
        if (!PeerBrushes.TryGetValue(color, out var brush))
        {
            brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            PeerBrushes[color] = brush;
        }
        return brush;
    }

    internal static Border Avatar(Peer p, double size, bool first)
    {
        var avatar = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new(size / 2),
            Background = PeerBrush(p.Color),
            BorderThickness = new(1),
            Margin = new(first ? 0 : -size / 3, 0, 0, 0),
            ToolTip = p.Tooltip,
            Child = new TextBlock
            {
                Text = p.Initials,
                FontSize = size * 0.45,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        avatar.SetResourceReference(Border.BorderBrushProperty, "ApplicationBackgroundBrush");
        return avatar;
    }
}

/// <summary>"{Name} is also viewing this request…" for the open tab's item; collapsed when nobody else is.</summary>
public sealed class PresenceBanner : Border
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(object), typeof(PresenceBanner), new(null, (d, _) => ((PresenceBanner)d).Refresh()));

    readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

    public PresenceBanner()
    {
        Visibility = Visibility.Collapsed;
        CornerRadius = new(6);
        Padding = new(10, 4, 10, 4);
        BorderThickness = new(1);
        SetResourceReference(BackgroundProperty, "CardBackgroundFillColorSecondaryBrush");
        SetResourceReference(BorderBrushProperty, "CardStrokeColorDefaultBrush");
        _text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        Child = _text;
        Loaded += (_, _) => { RealtimeSession.PresenceUpdated += Refresh; Refresh(); };
        Unloaded += (_, _) => RealtimeSession.PresenceUpdated -= Refresh;
    }

    public object? Item
    {
        get => GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    void Refresh()
    {
        var viewers = Item is TreeItem item && RealtimeSession.Current is { } s ? s.ViewersOf(item.Id) : [];
        Visibility = viewers.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (viewers.Count == 0) return;
        var who = viewers.Count == 1 ? viewers[0].DisplayName : $"{viewers[0].DisplayName} and {viewers.Count - 1} other(s)";
        var what = Item is Folder ? "folder" : "request";
        _text.Text = $"{who} {(viewers.Count == 1 ? "is" : "are")} also viewing this {what} — changes are shared when either of you saves";
    }
}
