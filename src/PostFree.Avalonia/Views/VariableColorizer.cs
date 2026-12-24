using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace PostFree.Desktop.Views;

/// <summary>
/// Colours <c>{{variables}}</c> in an editable <see cref="CodeEditor"/> by state (as <see cref="VariableHighlight"/>), hover
/// shows value and scope, Ctrl+Click edits. AvaloniaEdit only colourizes visible lines, so multi-MB documents cost nothing extra.
/// Off for read-only editors and with <c>views:VariableHighlight.IsEnabled="False"</c>.
/// </summary>
sealed class VariableColorizer : DocumentColorizingTransformer
{
    // NOTE: longer lines (minified multi-MB JSON) are skipped; scan only the visible columns if that ever matters.
    const int MaxLine = 20_000;

    readonly CodeEditor _editor;
    readonly List<VariableToken> _tokens = [];
    VariableToken? _tipToken;
    VariableResolver? _resolver;
    bool _resolved, _sawTokens;
    IBrush? _defined, _definedBg, _undefined, _dynamic, _dynamicBg;

    public VariableColorizer(CodeEditor editor)
    {
        _editor = editor;
        var view = editor.TextArea.TextView;
        view.LineTransformers.Add(this); // after the syntax colorizer, so these colours win
        ToolTip.SetShowDelay(view, 250);
        view.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, handledEventsToo: true);
        view.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel); // before the caret moves
        editor.AttachedToVisualTree += (_, _) =>
        {
            VariableHighlight.Refresh += Reset;
            Reset();
        };
        editor.DetachedFromVisualTree += (_, _) => VariableHighlight.Refresh -= Reset;
        editor.ActualThemeVariantChanged += (_, _) => Reset();
        editor.DataContextChanged += (_, _) => Reset(); // the cached resolver belongs to the previous tab
        // Variables may have changed elsewhere: re-resolve, and redraw only if the visible lines showed any.
        editor.PointerEntered += (_, _) =>
        {
            _resolved = false;
            if (_sawTokens) Reset();
        };
    }

    /// <summary>The token the pointer is on (a right-click's), else the one at the caret.</summary>
    public VariableToken? Current => !Active || _editor.Document is not { } doc ? null
        : _tipToken ?? (Scan(doc, doc.GetLineByOffset(_editor.CaretOffset)) ? _tokens.Find(t => t.Contains(_editor.CaretOffset)) : null);

    bool Active => !_editor.IsReadOnly && VariableHighlight.GetIsEnabled(_editor);

    public void Reset()
    {
        _resolved = false;
        _defined = null;
        _sawTokens = false;
        if (Active) _editor.TextArea.TextView.Redraw();
    }

    VariableResolver? Resolver()
    {
        if (!_resolved)
        {
            _resolver = VariableHighlight.ResolverFor(_editor);
            _resolved = true;
        }
        return _resolver;
    }

    /// <summary>Tokens on <paramref name="line"/> into <see cref="_tokens"/>; false when it has none or is too long.</summary>
    bool Scan(TextDocument doc, DocumentLine line)
    {
        _tokens.Clear();
        if (line.Length is 0 or > MaxLine || doc.IndexOf("{{", line.Offset, line.Length, StringComparison.Ordinal) < 0
            || Resolver() is not { } r)
            return false;
        r.Scan(doc.GetText(line), line.Offset, _tokens);
        return _tokens.Count > 0;
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (!Active || !Scan(CurrentContext.Document, line)) return;
        _sawTokens = true;
        if (_defined is null)
        {
            _defined = Brush("VariableDefinedBrush");
            _definedBg = Brush("VariableDefinedBackgroundBrush");
            _undefined = Brush("VariableUndefinedBrush");
            _dynamic = Brush("VariableDynamicBrush");
            _dynamicBg = Brush("VariableDynamicBackgroundBrush");
        }
        foreach (var t in _tokens)
        {
            var state = t.State;
            ChangeLinePart(t.Start, t.Start + t.Length, e =>
            {
                switch (state)
                {
                    case VariableState.Undefined:
                        e.TextRunProperties.SetForegroundBrush(_undefined);
                        e.TextRunProperties.SetTextDecorations(TextDecorations.Underline);
                        break;
                    case VariableState.Dynamic or VariableState.Prompt:
                        e.TextRunProperties.SetForegroundBrush(_dynamic);
                        e.BackgroundBrush = _dynamicBg;
                        break;
                    default:
                        e.TextRunProperties.SetForegroundBrush(_defined);
                        e.BackgroundBrush = _definedBg;
                        break;
                }
            });
        }
    }

    VariableToken? TokenAt(PointerEventArgs e)
    {
        var view = _editor.TextArea.TextView;
        if (!Active || _editor.Document is not { } doc || view.GetPositionFloor(e.GetPosition(view) + view.ScrollOffset) is not { } pos
            || pos.Line < 1 || pos.Line > doc.LineCount || !Scan(doc, doc.GetLineByNumber(pos.Line)))
            return null;
        var offset = doc.GetOffset(pos.Location);
        return _tokens.Find(t => t.Contains(offset));
    }

    void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var view = _editor.TextArea.TextView;
        var t = TokenAt(e);
        if (t is not null && t == _tipToken) return; // one tip per token (a fake-data sample), not per pointer move
        _tipToken = t;
        var tip = t is null ? null : VariableHighlight.Tip(t);
        if (!Equals(ToolTip.GetTip(view), tip)) ToolTip.SetTip(view, tip);
    }

    void OnPointerPressed(object? sender, PointerPressedEventArgs e) => VariableHighlight.TryEdit(_editor, e, TokenAt(e));

    IBrush? Brush(string key) => _editor.TryFindResource(key, _editor.ActualThemeVariant, out var value) ? value as IBrush : null;
}
