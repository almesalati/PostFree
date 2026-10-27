using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Overlapping initials of teammates viewing <see cref="ItemId"/> (max 3, then "+n"). Built in code and empty when nobody
/// is there, because it sits in virtualized tree rows and tab headers.
/// </summary>
public sealed class PresenceAvatars : StackPanel
{
    public static readonly StyledProperty<Guid?> ItemIdProperty = AvaloniaProperty.Register<PresenceAvatars, Guid?>(nameof(ItemId));

    IReadOnlyList<Peer> _shown = [];

    public PresenceAvatars()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        IsVisible = false;
    }

    public Guid? ItemId
    {
        get => GetValue(ItemIdProperty);
        set => SetValue(ItemIdProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RealtimeSession.PresenceUpdated += Refresh;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        RealtimeSession.PresenceUpdated -= Refresh;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemIdProperty) Refresh();
    }

    void Refresh()
    {
        IReadOnlyList<Peer> viewers = ItemId is { } id && RealtimeSession.Current is { } s ? s.ViewersOf(id) : [];
        if (viewers.SequenceEqual(_shown)) return;
        _shown = viewers;
        Children.Clear();
        IsVisible = viewers.Count > 0;
        foreach (var p in viewers.Take(3)) Children.Add(Avatar(p, 16, first: Children.Count == 0));
        if (viewers.Count > 3)
            Children.Add(new TextBlock { Text = $"+{viewers.Count - 3}", Theme = AppThemes.Get("CaptionTextTheme"), Margin = new(3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
    }

    static readonly Dictionary<string, IBrush> PeerBrushes = [];

    /// <summary>One immutable brush per peer color ("#RRGGBB" from <see cref="Peer.Color"/>).</summary>
    internal static IBrush PeerBrush(string color)
    {
        if (!PeerBrushes.TryGetValue(color, out var brush))
            PeerBrushes[color] = brush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse(color));
        return brush;
    }

    /// <summary>Binding converter: <see cref="Peer.Color"/> → brush (PresenceBar).</summary>
    public static IValueConverter PeerBrushConverter { get; } = new FuncValueConverter<string?, IBrush?>(c => c is null ? null : PeerBrush(c));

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
            Child = new TextBlock
            {
                Text = p.Initials,
                FontSize = size * 0.45,
                FontWeight = FontWeight.SemiBold,
                // NOTE: white on the fixed peer palette (Peer.Color, mid-tone colors that are the same in light and dark), as WPF.
                // Lift to a palette key if the peer colors ever become theme-dependent.
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        ToolTip.SetTip(avatar, p.Tooltip);
        avatar.Bind(Border.BorderBrushProperty, avatar.GetResourceObservable("SolidBackgroundFillColorBaseBrush"));
        return avatar;
    }
}

/// <summary>"{Name} is also viewing this request…" for the open tab's item; hidden when nobody else is.</summary>
public sealed class PresenceBanner : Border
{
    public static readonly StyledProperty<object?> ItemProperty = AvaloniaProperty.Register<PresenceBanner, object?>(nameof(Item));

    readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

    public PresenceBanner()
    {
        IsVisible = false;
        CornerRadius = new(6);
        Padding = new(10, 4, 10, 4);
        BorderThickness = new(1);
        this.Bind(BackgroundProperty, this.GetResourceObservable("CardBackgroundFillColorSecondaryBrush"));
        this.Bind(BorderBrushProperty, this.GetResourceObservable("CardStrokeColorDefaultBrush"));
        _text.Bind(TextBlock.ForegroundProperty, _text.GetResourceObservable("TextFillColorSecondaryBrush"));
        Child = _text;
    }

    public object? Item
    {
        get => GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RealtimeSession.PresenceUpdated += Refresh;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        RealtimeSession.PresenceUpdated -= Refresh;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemProperty) Refresh();
    }

    void Refresh()
    {
        var viewers = Item is TreeItem item && RealtimeSession.Current is { } s ? s.ViewersOf(item.Id) : [];
        IsVisible = viewers.Count > 0;
        if (viewers.Count == 0) return;
        var who = viewers.Count == 1 ? viewers[0].DisplayName : $"{viewers[0].DisplayName} and {viewers.Count - 1} other(s)";
        var what = Item is Folder ? "folder" : "request";
        _text.Text = $"{who} {(viewers.Count == 1 ? "is" : "are")} also viewing this {what} — changes are shared when either of you saves";
    }
}
