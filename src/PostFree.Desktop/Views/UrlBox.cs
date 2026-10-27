using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PostFree.Core.Import;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The URL field of request, WebSocket and gRPC tabs. <c>{{variables}}</c> get a tinted marker (green: resolves, red: unknown)
/// drawn by an adorner 150 ms after typing stops, so keystrokes never pay for it. Hover shows value and scope; Ctrl+Click edits it.
/// Pasting a curl command runs <see cref="CurlCommand"/> instead of inserting the text.
/// </summary>
public sealed partial class UrlBox : Wpf.Ui.Controls.TextBox
{
    public static readonly DependencyProperty CurlCommandProperty = DependencyProperty.Register(
        nameof(CurlCommand), typeof(ICommand), typeof(UrlBox));

    readonly DispatcherTimer _debounce;
    readonly List<Span> _spans = [];
    MarkerAdorner? _adorner;

    sealed record Span(int Start, int Length, string Name, VariableEntry? Info);

    public UrlBox()
    {
        SetResourceReference(StyleProperty, typeof(Wpf.Ui.Controls.TextBox));
        SetResourceReference(FontFamilyProperty, "MonoFont");
        _debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => Highlight(), Dispatcher);
        _debounce.Stop();
        DataObject.AddPastingHandler(this, OnPaste);
        Loaded += (_, _) => Schedule();
        Unloaded += (_, _) => _debounce.Stop();
        IsVisibleChanged += (_, _) =>
        {
            _adorner?.InvalidateVisual();
            Schedule();
        };
        SizeChanged += (_, _) => Schedule();
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => Schedule()));
        ToolTipService.SetInitialShowDelay(this, 250);
    }

    public ICommand? CurlCommand
    {
        get => (ICommand?)GetValue(CurlCommandProperty);
        set => SetValue(CurlCommandProperty, value);
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        // Old markers would sit on shifted text: drop them now (cheap), redraw when typing pauses.
        if (_spans.Count > 0)
        {
            _spans.Clear();
            _adorner?.InvalidateVisual();
        }
        Schedule();
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        Schedule(); // the environment may have changed since the last pass
    }

    void Schedule()
    {
        _debounce.Stop();
        if (IsVisible) _debounce.Start();
    }

    void Highlight()
    {
        _debounce.Stop();
        var t = Perf.Now;
        _spans.Clear();
        var text = Text;
        if (text.Contains("{{", StringComparison.Ordinal) && VariableMenu.FindTab(this) is { } tab)
        {
            var ctx = VariableMenu.Context(tab);
            var env = tab.Owner.ActiveEnvironment?.Name;
            foreach (Match m in VarPattern().Matches(text))
            {
                var name = m.Groups[1].Value;
                _spans.Add(new Span(m.Index, m.Length, name, VariableMenu.Lookup(ctx, name, env)));
            }
        }
        if (_spans.Count > 0 && _adorner is null && AdornerLayer.GetAdornerLayer(this) is { } layer)
            layer.Add(_adorner = new MarkerAdorner(this) { IsHitTestVisible = false });
        _adorner?.InvalidateVisual();
        Perf.Log("url variable highlight", t);
    }

    Span? SpanAt(Point p)
    {
        var index = GetCharacterIndexFromPoint(p, snapToText: false);
        return index < 0 ? null : _spans.Find(s => index >= s.Start && index < s.Start + s.Length);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var span = SpanAt(e.GetPosition(this));
        ToolTip = span switch
        {
            null => null,
            { Info: null } => $"{{{{{span.Name}}}}} is not defined\nCtrl+Click to add it to an environment",
            { Info.Value: null } => $"{{{{{span.Name}}}}}: generated per request ({span.Info.Scope})",
            _ => $"{{{{{span.Name}}}}} = {VariableMenu.Truncate(span.Info.Value!, 200)}\n{span.Info.Scope} · Ctrl+Click to edit",
        };
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && SpanAt(e.GetPosition(this)) is { } span
            && VariableMenu.FindTab(this) is RequestTabViewModel tab)
        {
            tab.EditVariable(span.Name, span.Info?.Scope);
            e.Handled = true;
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }

    void OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (CurlCommand is not { } command || e.DataObject.GetData(DataFormats.UnicodeText) is not string text || !CurlConverter.LooksLikeCurl(text))
            return;
        e.CancelCommand();
        if (command.CanExecute(text)) command.Execute(text);
    }

    [GeneratedRegex(@"\{\{\s*([^{}\s]+)\s*\}\}")]
    private static partial Regex VarPattern();

    /// <summary>Draws the variable markers over the text box (clipped to it).</summary>
    sealed class MarkerAdorner(UrlBox box) : Adorner(box)
    {
        protected override void OnRender(DrawingContext dc)
        {
            if (box._spans.Count == 0 || !box.IsVisible) return;
            var ok = box.TryFindResource("SystemFillColorSuccessBrush") as Brush ?? Brushes.SeaGreen;
            var bad = box.TryFindResource("SystemFillColorCriticalBrush") as Brush ?? Brushes.IndianRed;
            dc.PushClip(new RectangleGeometry(new Rect(2, 0, Math.Max(0, box.ActualWidth - 4), box.ActualHeight)));
            foreach (var s in box._spans)
            {
                if (s.Start + s.Length > box.Text.Length) continue;
                var a = box.GetRectFromCharacterIndex(s.Start);
                var b = box.GetRectFromCharacterIndex(s.Start + s.Length - 1, trailingEdge: true);
                if (a.IsEmpty || b.IsEmpty || b.Right <= a.Left) continue;
                var brush = s.Info is null ? bad : ok;
                var rect = new Rect(a.Left - 1, a.Top, b.Right - a.Left + 2, a.Height);
                dc.PushOpacity(0.16);
                dc.DrawRoundedRectangle(brush, null, rect, 3, 3);
                dc.Pop();
                dc.DrawRectangle(brush, null, new Rect(rect.Left + 1, rect.Bottom - 1.5, rect.Width - 2, 1.5));
            }
            dc.Pop();
        }
    }
}
