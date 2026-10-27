using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PostFree.Core.Import;
using PostFree.Core.Http;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The URL field of request, WebSocket and gRPC tabs. <c>{{variables}}</c> get a tinted marker (green: resolves, red: unknown)
/// drawn on the adorner layer 150 ms after typing stops, so keystrokes never pay for it. Hover shows value and scope;
/// Ctrl+Click (Cmd+Click on macOS) edits it. Pasting a curl command runs <see cref="CurlCommand"/> instead of inserting the text.
/// </summary>
public sealed partial class UrlBox : TextBox
{
    public static readonly StyledProperty<ICommand?> CurlCommandProperty = AvaloniaProperty.Register<UrlBox, ICommand?>(nameof(CurlCommand));

    static readonly string ClickModifier = OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";

    readonly DispatcherTimer _debounce;
    readonly List<Span> _spans = [];
    readonly MarkerLayer _markers;
    TextPresenter? _presenter;
    bool _pasting;

    sealed record Span(int Start, int Length, string Name, VariableEntry? Info);

    // FluentAvalonia's TextBox template and styles.
    protected override Type StyleKeyOverride => typeof(TextBox);


    public UrlBox()
    {
        this.Bind(FontFamilyProperty, this.GetResourceObservable("MonoFont"));
        _debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => Highlight());
        _debounce.Stop();
        _markers = new MarkerLayer(this);
        AddHandler(PastingFromClipboardEvent, OnPaste);
        AddHandler(PointerPressedEvent, OnPointerPressedPreview, RoutingStrategies.Tunnel); // before the TextBox moves the caret
        AddHandler(ScrollViewer.ScrollChangedEvent, (_, _) => _markers.InvalidateVisual());
        ToolTip.SetShowDelay(this, 250);
    }

    public ICommand? CurlCommand
    {
        get => GetValue(CurlCommandProperty);
        set => SetValue(CurlCommandProperty, value);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _presenter = e.NameScope.Find<TextPresenter>("PART_TextPresenter");
        // A visual child above the template, not an adorner: the adorner layer would draw over overlays such as the command palette.
        VisualChildren.Add(_markers);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _markers.Measure(availableSize);
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        _markers.Arrange(new Rect(size));
        return size;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Schedule();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _debounce.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            // Old markers would sit on shifted text: drop them now (cheap), redraw when typing pauses.
            if (_spans.Count > 0)
            {
                _spans.Clear();
                _markers.InvalidateVisual();
            }
            Schedule();
        }
        else if (change.Property == BoundsProperty) _markers.InvalidateVisual();
        else if (change.Property == IsVisibleProperty) Schedule();
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        Schedule(); // the environment may have changed since the last pass
    }

    void Schedule()
    {
        _debounce.Stop();
        if (IsEffectivelyVisible) _debounce.Start();
    }

    void Highlight()
    {
        _debounce.Stop();
        var t = Perf.Now;
        _spans.Clear();
        var text = Text ?? "";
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
        _markers.InvalidateVisual();
        Perf.Log("url variable highlight", t);
    }

    Span? SpanAt(PointerEventArgs e)
    {
        if (_spans.Count == 0 || _presenter is null) return null;
        var hit = _presenter.TextLayout.HitTestPoint(e.GetPosition(_presenter));
        if (!hit.IsInside) return null;
        var index = hit.CharacterHit.FirstCharacterIndex;
        return _spans.Find(s => index >= s.Start && index < s.Start + s.Length);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var span = SpanAt(e);
        string? tip = span switch
        {
            null => null,
            { Info: null } => $"{{{{{span.Name}}}}} is not defined\n{ClickModifier}+Click to add it to an environment",
            { Info.Value: null } => FakeData.Describe(span.Name) ?? $"{{{{{span.Name}}}}}: generated per request ({span.Info.Scope})",
            _ => $"{{{{{span.Name}}}}} = {VariableMenu.Truncate(span.Info.Value!, 200)}\n{span.Info.Scope} · {ClickModifier}+Click to edit",
        };
        if (!Equals(ToolTip.GetTip(this), tip)) ToolTip.SetTip(this, tip);
    }

    void OnPointerPressedPreview(object? sender, PointerPressedEventArgs e)
    {
        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (e.KeyModifiers == command && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && SpanAt(e) is { } span
            && VariableMenu.FindTab(this) is RequestTabViewModel tab)
        {
            tab.EditVariable(span.Name, span.Info?.Scope);
            e.Handled = true;
        }
    }

    void OnPaste(object? sender, RoutedEventArgs e)
    {
        if (_pasting || CurlCommand is null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        e.Handled = true; // the clipboard is async: read it first, then run the command or paste normally
        _ = PasteAsync(clipboard);
    }

    async Task PasteAsync(IClipboard clipboard)
    {
        var text = await clipboard.TryGetTextAsync();
        if (text is not null && CurlConverter.LooksLikeCurl(text) && CurlCommand is { } command)
        {
            if (command.CanExecute(text)) command.Execute(text);
            return;
        }
        _pasting = true;
        try { Paste(); }
        finally { _pasting = false; }
    }

    [GeneratedRegex(@"\{\{\s*(\$[^{}]*?|[^{}\s]+)\s*\}\}")] // as VariableContext: only {{$name args}} takes spaces
    private static partial Regex VarPattern();

    /// <summary>Draws the variable markers over the text box (clipped to it). Positions come from the text layout at render time.</summary>
    sealed class MarkerLayer : Control
    {
        readonly UrlBox _box;

        public MarkerLayer(UrlBox box)
        {
            _box = box;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext dc)
        {
            if (_box._spans.Count == 0 || !_box.IsEffectivelyVisible || _box._presenter is not { } presenter
                || presenter.TranslatePoint(default, _box) is not { } origin
                || Brush("SystemFillColorSuccessBrush") is not { } ok || Brush("SystemFillColorCriticalBrush") is not { } bad)
                return;
            var length = (_box.Text ?? "").Length;
            using var clip = dc.PushClip(new Rect(2, 0, Math.Max(0, _box.Bounds.Width - 4), _box.Bounds.Height));
            foreach (var s in _box._spans)
            {
                if (s.Start + s.Length > length) continue;
                Rect? range = null;
                foreach (var r in presenter.TextLayout.HitTestTextRange(s.Start, s.Length)) range = range?.Union(r) ?? r;
                if (range is not { Width: > 0 } a) continue;
                var brush = s.Info is null ? bad : ok;
                var rect = new Rect(origin.X + a.X - 1, origin.Y + a.Y, a.Width + 2, a.Height);
                using (dc.PushOpacity(0.16)) dc.DrawRectangle(brush, null, rect, 3, 3);
                dc.DrawRectangle(brush, null, new Rect(rect.Left + 1, rect.Bottom - 1.5, rect.Width - 2, 1.5));
            }
        }

        IBrush? Brush(string key) => _box.TryFindResource(key, _box.ActualThemeVariant, out var value) ? value as IBrush : null;
    }
}
