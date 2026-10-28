using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using PostFree.Core.Git;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class CommitGraphWindow : ToolWindow
{
    public CommitGraphWindow() => InitializeComponent();
}

/// <summary>
/// The history graph, drawn (<see cref="DrawnRowList"/>): per row the lanes (<see cref="GraphLayout"/>; curves where a lane forks or
/// merges, a dot on the commit, a ring on a merge), then the ref badges (branches, origin branches, tags; the checked-out branch bold)
/// and the summary (a commit's checked-out branch first, bold), and below in caption size the author, how long ago and the short sha. Lane colours cycle through the theme's
/// method colours (a categorical palette that already has light and dark values). A search shows plain rows (no lanes).
/// Right-click selects the row under the pointer before the context menu opens.
/// </summary>
public sealed class CommitGraphList : DrawnRowList
{
    public static readonly StyledProperty<IReadOnlyList<GraphItem>?> ItemsProperty =
        AvaloniaProperty.Register<CommitGraphList, IReadOnlyList<GraphItem>?>(nameof(Items));
    public static readonly StyledProperty<GraphItem?> SelectedItemProperty =
        AvaloniaProperty.Register<CommitGraphList, GraphItem?>(nameof(SelectedItem), defaultBindingMode: BindingMode.TwoWay);

    const double Lane = 14, Dot = 4, BadgePadX = 5, BadgeGap = 4;

    static readonly string[] LaneBrushes =
        ["MethodGetBrush", "MethodPostBrush", "MethodPutBrush", "MethodPatchBrush", "MethodDeleteBrush", "MethodGqlBrush", "MethodGrpcBrush", "MethodWsBrush"];

    readonly Dictionary<GraphItem, (FormattedText Summary, FormattedText Detail, List<(FormattedText Text, IBrush? Tint)> Refs)> _texts = [];
    readonly HashSet<GraphItem> _painted = [];
    readonly Dictionary<int, Pen> _pens = [];
    int _lanes;

    static CommitGraphList()
    {
        AffectsMeasure<CommitGraphList>(ItemsProperty);
        AffectsRender<CommitGraphList>(SelectedItemProperty);
    }

    public IReadOnlyList<GraphItem>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public GraphItem? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    protected override int Count => Items?.Count ?? 0;

    public override int SelectedRow => SelectedItem is { } selected && Items is { } items ? IndexOf(items, selected) : -1;

    public override void SelectRow(int index) => SelectedItem = Items![index];

    public override string RowName(int index)
    {
        var c = Items![index].Commit;
        var refs = c.Refs.Count > 0 ? $" ({string.Join(", ", c.Refs)})" : "";
        return $"{c.Summary}{refs}, {c.Author}, {Ago(c.When)}, {c.ShortSha}";
    }

    protected override object? RowTip(int index) => Items![index].Tip;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsProperty)
        {
            _lanes = 0;
            foreach (var item in Items ?? []) _lanes = Math.Max(_lanes, item.Row?.Lanes ?? 0);
            ItemsReset();
        }
        else if (change.Property == SelectedItemProperty)
            SelectionMoved(change.OldValue is GraphItem old && Items is { } items ? IndexOf(items, old) : -1, SelectedRow);
    }

    static int IndexOf(IReadOnlyList<GraphItem> items, GraphItem item)
    {
        for (var i = 0; i < items.Count; i++) if (ReferenceEquals(items[i], item)) return i;
        return -1;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed && Items is { Count: > 0 } items)
        {
            var row = (int)(e.GetPosition(this).Y / Math.Max(1, MeasureRow()));
            if (row >= 0 && row < items.Count) SelectRow(row);
        }
        base.OnPointerPressed(e);
    }

    protected override double MeasureRow() => Math.Ceiling(Text("Ag", FontSize, null).Height + Text("Ag", CaptionSize, null).Height) + 2 * PadY + 2;

    protected override void ClearTexts()
    {
        _texts.Clear();
        _pens.Clear();
    }

    IBrush? LaneBrush(int lane) => Brush(LaneBrushes[lane % LaneBrushes.Length]);

    Pen? LanePen(int lane)
    {
        if (_pens.TryGetValue(lane % LaneBrushes.Length, out var pen)) return pen;
        if (LaneBrush(lane) is not { } brush) return null;
        return _pens[lane % LaneBrushes.Length] = new Pen(brush, 1.5, lineCap: PenLineCap.Round);
    }

    protected override void RenderRow(DrawingContext context, int index, Rect box)
    {
        var item = Items![index];
        _painted.Add(item);
        var c = item.Commit;
        if (!_texts.TryGetValue(item, out var t))
        {
            var refs = new List<(FormattedText, IBrush?)>(c.Refs.Count);
            foreach (var name in c.Refs)
            {
                var head = c.IsHead && refs.Count == 0; // the checked-out branch comes first
                var tint = name.StartsWith("tag: ", StringComparison.Ordinal) ? Brush("SystemFillColorCautionBrush")
                    : name.StartsWith("origin/", StringComparison.Ordinal) ? Brush("TextFillColorSecondaryBrush")
                    : Brush("AccentTextFillColorPrimaryBrush");
                var text = Text(name.StartsWith("tag: ", StringComparison.Ordinal) ? "⌂ " + name[5..] : name, CaptionSize, tint, head ? FontWeight.Bold : FontWeight.SemiBold);
                text.MaxLineCount = 1;
                refs.Add((text, tint));
            }
            t = (Text(c.Summary, FontSize, Brush("TextFillColorPrimaryBrush")),
                Text($"{c.Author} · {Ago(c.When)} · {c.ShortSha}", CaptionSize, Brush("TextFillColorSecondaryBrush")), refs);
            t.Summary.Trimming = t.Detail.Trimming = TextTrimming.CharacterEllipsis;
            t.Summary.MaxLineCount = t.Detail.MaxLineCount = 1;
            _texts[item] = t;
        }

        var x = PadX + 4;
        if (item.Row is { } row)
        {
            DrawLanes(context, item, row, box, x);
            x += Math.Max(1, _lanes) * Lane + 6;
        }

        // Ref badges, then the summary in what is left.
        var y = box.Y + PadY + 1;
        var right = box.Right - PadX;
        foreach (var (text, tint) in t.Refs)
        {
            var width = text.WidthIncludingTrailingWhitespace + 2 * BadgePadX;
            if (x + width > right - 40) break;
            var pill = new Rect(x, y, width, text.Height);
            if (tint is not null) using (context.PushOpacity(0.14)) context.DrawRectangle(tint, null, pill, 4, 4);
            context.DrawText(text, new Point(x + BadgePadX, y));
            x += width + BadgeGap;
        }
        var room = Math.Max(1, right - x);
        if (t.Summary.MaxTextWidth != room) t.Summary.MaxTextWidth = room;
        context.DrawText(t.Summary, new Point(x, y + (t.Refs.Count > 0 ? (t.Refs[0].Text.Height - t.Summary.Height) / 2 : 0)));
        var detailX = item.Row is null ? PadX + 4 : PadX + 4 + Math.Max(1, _lanes) * Lane + 6;
        var detailRoom = Math.Max(1, right - detailX);
        if (t.Detail.MaxTextWidth != detailRoom) t.Detail.MaxTextWidth = detailRoom;
        context.DrawText(t.Detail, new Point(detailX, y + Math.Max(t.Summary.Height, t.Refs.Count > 0 ? t.Refs[0].Text.Height : 0)));
    }

    void DrawLanes(DrawingContext context, GraphItem item, GraphRow row, Rect box, double left)
    {
        double X(int lane) => left + lane * Lane + Lane / 2;
        var (top, mid, bottom) = (box.Top, box.Top + box.Height / 2, box.Bottom);
        foreach (var e in row.Edges)
        {
            if (LanePen(e.Bottom ? e.To : e.From) is not { } pen) continue;
            var (x1, y1, x2, y2) = e.Bottom ? (X(e.From), mid, X(e.To), bottom) : (X(e.From), top, X(e.To), mid);
            if (x1 == x2)
            {
                context.DrawLine(pen, new Point(x1, y1), new Point(x2, y2));
                continue;
            }
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(new Point(x1, y1), false);
                g.CubicBezierTo(new Point(x1, (y1 + y2) / 2), new Point(x2, (y1 + y2) / 2), new Point(x2, y2));
                g.EndFigure(false);
            }
            context.DrawGeometry(null, pen, geometry);
        }
        var center = new Point(X(row.Column), mid);
        if (item.Commit.Parents.Count > 1)
        {
            // A merge: a ring on the lane, hollow so the lines meeting there stay readable.
            if (LanePen(row.Column) is { } ring) context.DrawEllipse(Brush("SolidBackgroundFillColorBaseBrush"), new Pen(ring.Brush, 2), center, Dot, Dot);
        }
        else if (LaneBrush(row.Column) is { } fill) context.DrawEllipse(fill, null, center, Dot, Dot);
    }

    protected override void OnRowsRendered()
    {
        if (_texts.Count > 8 * _painted.Count + 64)
            foreach (var key in _texts.Keys.Where(k => !_painted.Contains(k)).ToList()) _texts.Remove(key);
        _painted.Clear();
    }

    /// <summary>"just now", "5 min ago", "3 h ago", "yesterday", "4 days ago", then the date.</summary>
    internal static string Ago(DateTimeOffset when)
    {
        var span = DateTimeOffset.Now - when;
        return span.TotalMinutes switch
        {
            < 1 => "just now",
            < 60 => $"{(int)span.TotalMinutes} min ago",
            < 24 * 60 => $"{(int)span.TotalHours} h ago",
            < 48 * 60 => "yesterday",
            < 7 * 24 * 60 => $"{(int)span.TotalDays} days ago",
            _ => when.LocalDateTime.ToString("d", CultureInfo.CurrentCulture),
        };
    }
}
