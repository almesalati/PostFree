using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using PostFree.Core.Sql;

namespace PostFree.Desktop.Views;

/// <summary>
/// Marks in the SQL editor: a light wash over the statement <c>Ctrl+Enter</c> runs (when the text has more than one), and a wavy
/// underline under the last error (the token the server pointed at, else its statement) with the message on hover. The error
/// clears as soon as the text is edited. AvaloniaEdit draws only the visible lines. Script editors use the underline alone
/// (<see cref="ScriptProblemMark"/>).
/// </summary>
sealed class SqlEditorMarks : IBackgroundRenderer
{
    // NOTE: the statement wash re-lexes the text on caret moves; above this size it is off (a pasted dump), lex incrementally if needed.
    const int MaxStatementText = 64 * 1024;

    readonly CodeEditor _editor;
    (int Start, int Length)? _statement, _error;
    string? _errorText;

    /// <param name="statements">False: only the error underline (script editors reuse it).</param>
    public SqlEditorMarks(CodeEditor editor, bool statements = true)
    {
        _editor = editor;
        var view = editor.TextArea.TextView;
        view.BackgroundRenderers.Add(this);
        if (statements) editor.TextArea.Caret.PositionChanged += (_, _) => UpdateStatement();
        editor.Document.Changed += (_, _) =>
        {
            if (_error is null) return;
            SetError(null, 0, null);
            ErrorCleared?.Invoke();
        };
        // After the variable colorizer's handler: over the underline, the error's message is the tip.
        view.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, handledEventsToo: true);
    }

    /// <summary>The text was edited while an error was shown.</summary>
    public event Action? ErrorCleared;

    public KnownLayer Layer => KnownLayer.Selection;

    /// <summary>Underlines <paramref name="length"/> characters from <paramref name="start"/> (null: none).</summary>
    public void SetError(int? start, int length, string? text)
    {
        var doc = _editor.Document;
        _error = start is int s && s >= 0 && s < doc.TextLength ? (s, Math.Clamp(length, 1, doc.TextLength - s)) : null;
        _errorText = _error is null ? null : text;
        _editor.TextArea.TextView.InvalidateLayer(Layer);
    }

    void UpdateStatement()
    {
        var doc = _editor.Document;
        (int, int)? now = null;
        if (doc.TextLength is > 0 and <= MaxStatementText)
        {
            var parts = SqlText.Split(doc.Text);
            if (parts.Count > 1) now = SqlText.StatementAt(parts, _editor.CaretOffset);
        }
        if (now == _statement) return;
        _statement = now;
        _editor.TextArea.TextView.InvalidateLayer(Layer);
    }

    public void Draw(TextView textView, DrawingContext dc)
    {
        if (!textView.VisualLinesValid || textView.VisualLines.Count == 0) return;
        var length = _editor.Document.TextLength;
        if (_statement is var (ss, sl) && ss + sl <= length && Brush("EditorStatementBrush") is { } wash)
            foreach (var r in BackgroundGeometryBuilder.GetRectsForSegment(textView, new TextSegment { StartOffset = ss, Length = sl }, extendToFullWidthAtLineEnd: true))
                dc.FillRectangle(wash, r);
        if (_error is var (es, el) && es + el <= length && Brush("SystemFillColorCriticalBrush") is { } red)
        {
            var pen = new Pen(red, 1.2);
            foreach (var r in BackgroundGeometryBuilder.GetRectsForSegment(textView, new TextSegment { StartOffset = es, Length = el }))
                dc.DrawGeometry(null, pen, Wave(r.Left, r.Right, r.Bottom - 1.5));
        }
    }

    static StreamGeometry Wave(double left, double right, double y)
    {
        var geometry = new StreamGeometry();
        using var g = geometry.Open();
        g.BeginFigure(new Point(left, y), false);
        var up = true;
        for (var x = left + 2; x <= Math.Max(right, left + 4); x += 2, up = !up) g.LineTo(new Point(x, up ? y - 2 : y));
        g.EndFigure(false);
        return geometry;
    }

    void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_error is not var (start, length) || _errorText is null) return;
        var view = _editor.TextArea.TextView;
        if (view.GetPositionFloor(e.GetPosition(view) + view.ScrollOffset) is not { } pos || pos.Line < 1 || pos.Line > _editor.Document.LineCount) return;
        var offset = _editor.Document.GetOffset(pos.Location);
        if (offset >= start && offset <= start + length && !Equals(ToolTip.GetTip(view), _errorText)) ToolTip.SetTip(view, _errorText);
    }

    IBrush? Brush(string key) => _editor.TryFindResource(key, _editor.ActualThemeVariant, out var value) ? value as IBrush : null;
}
