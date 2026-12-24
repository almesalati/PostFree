using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Desktop.Converters;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// A sidebar tree row, drawn (DataContext: its <see cref="TreeNodeViewModel"/>): indent, chevron and folder / open folder / collection
/// icon or the request's method badge, the name (an empty folder adds a hint after it), the unsaved dot and a folder's request count,
/// laid out as columns 16, Auto, *, Auto, Auto. One control instead of the fifteen styled ones it replaces: the list attaches and styles
/// every row that comes into view (expand all, switching collection, scrolling) and that cost is per control; scrolling four rows into
/// view took ~3x less in the headless benchmark. Its child, the rename box, is arranged over the name column. The tooltip is the
/// part's under the pointer.
/// </summary>
public sealed class TreeRowView : Decorator
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<TreeRowView>();
    public static readonly StyledProperty<double> FontSizeProperty = TextElement.FontSizeProperty.AddOwner<TreeRowView>();
    public static readonly StyledProperty<FontFamily> FontFamilyProperty = TextElement.FontFamilyProperty.AddOwner<TreeRowView>();

    // As the grid this replaces: chevron column, gaps after the icon / badge and before the dot and count, the badge pill.
    const double ChevronColumn = 16, Gap = 6, DotSize = 6, CountRight = 2, BadgeMinWidth = 38, BadgePadX = 5, BadgePadY = 1, BadgeSize = 10;
    const string Hint = "No requests yet. Ctrl+N";

    static readonly MethodBrushConverter MethodBrushes = new();

    TreeNodeViewModel? _watched;
    bool _attached;
    FormattedText? _name, _hint, _count, _badge, _mark;
    SymbolImage? _chevron, _icon;
    bool _built;
    double _left, _right, _badgeWidth;
    Rect _nameRect, _hintRect, _dotRect, _countRect, _markRect;
    string? _tipPart;

    static TreeRowView()
    {
        AffectsMeasure<TreeRowView>(FontSizeProperty, FontFamilyProperty, ForegroundProperty);
        AffectsRender<TreeRowView>(SearchMatch.TextProperty);
    }

    public TreeRowView()
    {
        ActualThemeVariantChanged += (_, _) => Reset();
        ResourcesChanged += (_, _) => Reset();
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    TreeNodeViewModel? Node => DataContext as TreeNodeViewModel;

    // ---- The node: re-drawn when what it shows changes ----

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_attached) Watch(Node);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Watch(Node);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        Watch(null); // a recycled row doesn't keep its last node alive or listen to it
    }

    void Watch(TreeNodeViewModel? node)
    {
        if (node == _watched) return;
        if (_watched is not null)
        {
            _watched.PropertyChanged -= OnNodeChanged;
            _watched.Children.CollectionChanged -= OnChildrenChanged;
        }
        _watched = node;
        if (node is not null)
        {
            node.PropertyChanged += OnNodeChanged;
            node.Children.CollectionChanged += OnChildrenChanged;
        }
        Reset();
    }

    void OnNodeChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(TreeNodeViewModel.Name) or nameof(TreeNodeViewModel.Badge) or nameof(TreeNodeViewModel.IsExpanded)
                or nameof(TreeNodeViewModel.IsEditing) or nameof(TreeNodeViewModel.IsDirty) or nameof(TreeNodeViewModel.ItemCount)
                or nameof(TreeNodeViewModel.Depth) or nameof(TreeNodeViewModel.GitMark) or null:
                Reset();
                break;
        }
    }

    /// <summary>A folder gaining its first or losing its last child swaps the hint and the count.</summary>
    void OnChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e) => Reset();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ForegroundProperty || change.Property == FontSizeProperty || change.Property == FontFamilyProperty) Reset();
    }

    void Reset()
    {
        _built = false;
        _name = _hint = _count = _badge = _mark = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>Theme brush of a change mark: the change kinds' colours of the changes list.</summary>
    static string MarkBrush(char mark) => mark switch
    {
        'A' => "SystemFillColorSuccessBrush",
        'D' => "SystemFillColorCriticalBrush",
        'R' => "AccentTextFillColorPrimaryBrush",
        'M' => "SystemFillColorCautionBrush",
        _ => "TextFillColorSecondaryBrush",
    };

    // ---- Layout ----

    IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    double Resource(string key, double fallback) => this.TryFindResource(key, ActualThemeVariant, out var value) && value is double d ? d : fallback;

    FormattedText Text(string text, double size, IBrush? brush, FontWeight weight = FontWeight.Normal) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(FontFamily, FontStyle.Normal, weight), size, brush)
        {
            Trimming = TextTrimming.CharacterEllipsis,
            MaxLineCount = 1,
        };

    SymbolImage Icon(ref SymbolImage? image, Symbol symbol, double size, IBrush? brush)
    {
        image ??= new SymbolImage();
        if (image.Symbol != symbol) image.Symbol = symbol;
        if (image.FontSize != size) image.FontSize = size;
        if (!ReferenceEquals(image.Foreground, brush)) image.Foreground = brush;
        return image;
    }

    /// <summary>Shapes the texts and sets up the icons for the node as it is now (after a change, a theme or font switch).</summary>
    void Build(TreeNodeViewModel node)
    {
        _built = true;
        var secondary = Brush("TextFillColorSecondaryBrush");
        var caption = Resource("CaptionTextBlockFontSize", FontSize - 2);
        _left = node.Indent + ChevronColumn;
        if (node.IsFolder)
        {
            var hasChildren = node.Children.Count > 0;
            Icon(ref _chevron, node.IsExpanded ? Symbol.ChevronDown : Symbol.ChevronRight, Resource("IconSizeSmall", 14), secondary);
            var icon = Icon(ref _icon, node.IsCollection ? Symbol.Box : node.IsExpanded ? Symbol.FolderOpen : Symbol.Folder, Resource("IconSize", 16), secondary);
            _left += icon.Size.Width + Gap;
            _hint = hasChildren || node.IsEditing ? null : Text(Hint, caption, secondary);
            _count = hasChildren ? Text(node.ItemCount.ToString(CultureInfo.CurrentCulture), caption, secondary) : null;
        }
        else
        {
            var brush = Brush((string)MethodBrushes.Convert(node.Badge, typeof(string), null, CultureInfo.InvariantCulture));
            _badge = Text(node.Badge, BadgeSize, brush, FontWeight.Bold);
            _badgeWidth = Math.Max(BadgeMinWidth, _badge.WidthIncludingTrailingWhitespace + 2 * BadgePadX);
            _left += _badgeWidth + Gap;
        }
        _name = node.IsEditing ? null : Text(node.Name, FontSize, Foreground, node.IsCollection ? FontWeight.SemiBold : FontWeight.Normal);
        _mark = node.GitMark == default ? null : Text(node.GitMark.ToString(), caption, Brush(MarkBrush(node.GitMark)), FontWeight.SemiBold);
        _right = (_mark is null ? 0 : Gap + _mark.WidthIncludingTrailingWhitespace) + (node.IsDirty ? Gap + DotSize : 0)
                 + (_count is null ? 0 : Gap + _count.WidthIncludingTrailingWhitespace + CountRight);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Node is not { } node) return default;
        if (!_built) Build(node);
        var star = Math.Max(0, availableSize.Width - _left - _right);
        var height = Math.Max(_name?.Height ?? 0, _icon?.Size.Height ?? 0);
        if (Child is { } child)
        {
            child.Measure(new Size(star, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        var name = (_name?.WidthIncludingTrailingWhitespace ?? 0) + (_hint is null ? 0 : Gap + _hint.WidthIncludingTrailingWhitespace);
        return new Size(Math.Min(availableSize.Width, _left + name + _right), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var star = Math.Max(0, finalSize.Width - _left - _right);
        var h = finalSize.Height;
        Child?.Arrange(new Rect(_left, 0, star, h));
        _nameRect = _hintRect = _dotRect = _countRect = _markRect = default;
        if (_name is not null)
        {
            if (_name.MaxTextWidth != star) _name.MaxTextWidth = Math.Max(star, 1);
            var width = Math.Min(_name.WidthIncludingTrailingWhitespace, star);
            _nameRect = new Rect(_left, Math.Floor((h - _name.Height) / 2), width, _name.Height);
            // An empty folder's hint gets what the name leaves, right-aligned and trimmed (gone if nothing is left).
            var room = star - width - Gap;
            if (_hint is not null && room > 8)
            {
                if (_hint.MaxTextWidth != room) _hint.MaxTextWidth = room;
                var hint = Math.Min(_hint.WidthIncludingTrailingWhitespace, room);
                _hintRect = new Rect(_left + star - hint, Math.Floor((h - _hint.Height) / 2), hint, _hint.Height);
            }
        }
        var x = _left + star;
        if (_mark is not null)
        {
            _markRect = new Rect(x + Gap, Math.Floor((h - _mark.Height) / 2), _mark.WidthIncludingTrailingWhitespace, _mark.Height);
            x += Gap + _mark.WidthIncludingTrailingWhitespace;
        }
        if (Node is { IsDirty: true })
        {
            _dotRect = new Rect(x + Gap, (h - DotSize) / 2, DotSize, DotSize);
            x += Gap + DotSize;
        }
        if (_count is not null) _countRect = new Rect(x + Gap, Math.Floor((h - _count.Height) / 2), _count.WidthIncludingTrailingWhitespace, _count.Height);
        return finalSize;
    }

    // ---- Paint ----

    public override void Render(DrawingContext context)
    {
        if (Node is not { } node || !_built) return;
        context.FillRectangle(Brushes.Transparent, new Rect(node.Indent, 0, Math.Max(0, Bounds.Width - node.Indent), Bounds.Height)); // takes clicks (not the indent)
        var h = Bounds.Height;
        if (node.IsFolder)
        {
            if (_chevron is { } chevron) context.DrawImage(chevron, new Rect(new Point(node.Indent, (h - chevron.Size.Height) / 2), chevron.Size));
            if (_icon is { } icon) context.DrawImage(icon, new Rect(new Point(node.Indent + ChevronColumn, (h - icon.Size.Height) / 2), icon.Size));
        }
        else if (_badge is { } badge)
        {
            var pill = new Rect(node.Indent + ChevronColumn, (h - badge.Height - 2 * BadgePadY) / 2, _badgeWidth, badge.Height + 2 * BadgePadY);
            if (Brush((string)MethodBrushes.Convert(node.Badge, typeof(string), null, CultureInfo.InvariantCulture)) is { } tint)
                using (context.PushOpacity(0.14)) context.DrawRectangle(tint, null, pill, 4, 4);
            context.DrawText(badge, new Point(pill.X + (pill.Width - badge.WidthIncludingTrailingWhitespace) / 2, pill.Y + BadgePadY));
        }
        if (_name is not null)
        {
            foreach (var (start, length) in SearchMatch.In(node.Name, SearchMatch.GetText(this)))
                if (_name.BuildHighlightGeometry(_nameRect.TopLeft, start, length) is { } found) context.DrawGeometry(Brush("SearchMatchBackgroundBrush"), null, found);
            context.DrawText(_name, _nameRect.TopLeft);
        }
        if (_hint is not null && _hintRect.Width > 0) context.DrawText(_hint, _hintRect.TopLeft);
        if (_mark is not null) context.DrawText(_mark, _markRect.TopLeft);
        if (_dotRect.Width > 0 && Brush("AccentFillColorDefaultBrush") is { } accent) context.DrawEllipse(accent, null, _dotRect);
        if (_count is not null) context.DrawText(_count, _countRect.TopLeft);
    }

    // ---- Tooltips: the name's (name, URL, location), the hint's, the dot's and the count's ----

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        var part = _markRect.Contains(p) ? "mark" : _dotRect.Contains(p) ? "dot" : _countRect.Contains(p) ? "count" : _hintRect.Contains(p) ? "hint" : _nameRect.Contains(p) ? "name" : null;
        if (part == _tipPart) return;
        _tipPart = part;
        ToolTip.SetTip(this, part switch
        {
            "mark" => Node?.GitMark switch
            {
                'A' => "Added since the last sync",
                'D' => "Deleted since the last sync",
                'R' => "Renamed since the last sync",
                'M' => "Modified since the last sync",
                _ => "Something inside changed since the last sync",
            },
            "dot" => "Unsaved changes",
            "count" => "Requests",
            "hint" => $"Select the folder for a new request ({ShortcutText.Display(AppShortcuts.NewRequest.Keys)})",
            "name" => Node?.ToolTip,
            _ => null,
        });
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _tipPart = null;
        ToolTip.SetTip(this, null);
    }
}
