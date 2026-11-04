using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using PostFree.Core.Terminal;

namespace PostFree.Desktop.Views;

// Fonts, colours, and turning a row of cells into backgrounds, glyph runs and decoration lines.
public sealed partial class TerminalView
{
    // Faces: 0 regular, 1 bold, 2 italic, 3 bold italic.
    readonly GlyphTypeface?[] _faces = new GlyphTypeface?[4];
    readonly Typeface[] _typefaces = new Typeface[4];
    readonly Dictionary<(int Code, int Face), GlyphTypeface?> _fallbacks = [];
    readonly Dictionary<Color, IBrush> _brushes = [];
    RunBuilder? _run;
    readonly Color[] _palette = new Color[16];
    FontFamily _family = FontFamily.Default;
    double _fontSize = 13, _cellWidth, _cellHeight = 16, _baseline, _underline, _strike, _lineThickness = 1;
    Color _foreground, _background, _cursorColor, _selectionColor, _matchColor;

    /// <summary>Fonts and colours from the theme and preferences; every row is rebuilt on the next frame.</summary>
    void Restyle()
    {
        _family = this.TryFindResource("MonoFont", ActualThemeVariant, out var f) && f is FontFamily family ? family : FontFamily.Default;
        var editorSize = this.TryFindResource("EditorFontSize", ActualThemeVariant, out var s) && s is double d && d > 0 ? d : 13;
        _fontSize = AppSettings.Current?.Terminal.FontSize is > 0 and var size ? size : editorSize;
        _typefaces[0] = new Typeface(_family);
        _typefaces[1] = new Typeface(_family, FontStyle.Normal, FontWeight.Bold);
        _typefaces[2] = new Typeface(_family, FontStyle.Italic);
        _typefaces[3] = new Typeface(_family, FontStyle.Italic, FontWeight.Bold);
        for (var i = 0; i < 4; i++)
        {
            try { _faces[i] = _typefaces[i].GlyphTypeface; }
            catch (InvalidOperationException) { _faces[i] = i == 0 ? null : _faces[0]; } // no such face: the regular one
        }
        _fallbacks.Clear();
        if (_faces[0] is { } regular)
        {
            var m = regular.Metrics;
            var scale = _fontSize / m.DesignEmHeight;
            var ascent = Math.Abs(m.Ascent) * scale;
            var descent = Math.Abs(m.Descent) * scale;
            _cellHeight = Math.Ceiling(ascent + descent + Math.Max(0, m.LineGap) * scale);
            _baseline = Math.Round((_cellHeight - ascent - descent) / 2 + ascent);
            _cellWidth = regular.CharacterToGlyphMap.TryGetGlyph('0', out var zero) && regular.TryGetHorizontalGlyphAdvance(zero, out var advance)
                ? advance * scale : _fontSize * 0.6;
            _lineThickness = Math.Max(1, Math.Round(m.UnderlineThickness * scale));
            _underline = Math.Min(_cellHeight - _lineThickness, _baseline + Math.Max(1, Math.Round(Math.Abs(m.UnderlinePosition) * scale)));
            _strike = _baseline - Math.Round(ascent * 0.3);
        }

        _foreground = ColourResource("TerminalForeground", Colors.Silver);
        _background = ColourResource("TerminalBackground", Colors.Black);
        _cursorColor = ColourResource("TerminalCursor", _foreground);
        _selectionColor = ColourResource("TerminalSelection", Color.FromArgb(0x60, 0x33, 0x99, 0xFF));
        _matchColor = ColourResource("TerminalFindMatch", Color.FromArgb(0x80, 0xF5, 0xD9, 0x0A));
        for (var i = 0; i < 16; i++) _palette[i] = ColourResource("TerminalColor" + i.ToString(CultureInfo.InvariantCulture), Colors.Gray);
        _brushes.Clear();
        _stale = true;
        if (_session is { } session) ApplyDefaultColours(session);
        InvalidateVisual();
        InvalidateMeasure();
        InvalidateArrange();
        RequestFrame();
    }

    Color ColourResource(string key, Color fallback) => this.TryFindResource(key, ActualThemeVariant, out var v) ? v switch
    {
        Color c => c,
        ISolidColorBrush b => b.Color,
        _ => fallback,
    } : fallback;

    /// <summary>So OSC 10 / 11 queries (vim's background detection) answer with what is on screen.</summary>
    void ApplyDefaultColours(TerminalSession session)
    {
        lock (session.Sync)
        {
            session.Emulator.DefaultForegroundRgb = (int)(_foreground.ToUInt32() & 0xFFFFFF);
            session.Emulator.DefaultBackgroundRgb = (int)(_background.ToUInt32() & 0xFFFFFF);
        }
    }

    IBrush Brush(Color c)
    {
        if (_brushes.TryGetValue(c, out var brush)) return brush;
        if (_brushes.Count >= 4096) _brushes.Clear(); // true-colour gradients would otherwise keep a brush per shade ever drawn
        return _brushes[c] = new ImmutableSolidColorBrush(c);
    }

    Color ColourOf(uint value, bool foreground)
    {
        if (value == TerminalColor.Default) return foreground ? _foreground : _background;
        if (TerminalColor.IsRgb(value)) return Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);
        var index = TerminalColor.Index(value);
        if (index < 16) return _palette[index];
        var rgb = TerminalColor.XtermRgb(index);
        return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    /// <summary>A cell's colours after inverse, reverse video, dim and invisible.</summary>
    (Color Fore, Color Back) Colours(in TerminalCell cell, bool reverse)
    {
        var fore = ColourOf(cell.Foreground, true);
        var back = ColourOf(cell.Background, false);
        if (((cell.Flags & CellFlags.Inverse) != 0) ^ reverse) (fore, back) = (back, fore);
        if ((cell.Flags & CellFlags.Dim) != 0) fore = Blend(fore, back);
        if ((cell.Flags & CellFlags.Invisible) != 0) fore = back;
        return (fore, back);

        static Color Blend(Color a, Color b) => Color.FromRgb((byte)((a.R + b.R) / 2), (byte)((a.G + b.G) / 2), (byte)((a.B + b.B) / 2));
    }

    static int FaceOf(CellFlags flags) => ((flags & CellFlags.Bold) != 0 ? 1 : 0) | ((flags & CellFlags.Italic) != 0 ? 2 : 0);

    /// <summary>The face that has a glyph for <paramref name="code"/>: the cell's own, else a system fallback (cached).</summary>
    GlyphTypeface? FaceFor(int code, int face)
    {
        var own = _faces[face] ?? _faces[0];
        if (own is null || own.CharacterToGlyphMap.ContainsGlyph(code)) return own;
        if (_fallbacks.TryGetValue((code, face), out var cached)) return cached;
        GlyphTypeface? found = own;
        if (FontManager.Current.TryMatchCharacter(code, _typefaces[face].Style, _typefaces[face].Weight, FontStretch.Normal, _family, CultureInfo.CurrentUICulture, out var match))
        {
            try { found = match.GlyphTypeface; }
            catch (InvalidOperationException) { }
        }
        _fallbacks[(code, face)] = found;
        return found;
    }

    /// <summary>Rebuilds a row's drawing: background spans, one glyph run per span of text in one face and colour, decoration lines.</summary>
    void Build(RowVisual visual, TerminalRow row, TerminalEmulator emu, int columns)
    {
        visual.Clear();
        (visual.Row, visual.Version, visual.Reverse) = (row, row.Version, emu.ReverseVideo);
        var cells = row.Cells;
        columns = Math.Min(columns, cells.Length); // a history row may be narrower than the screen
        var reverse = emu.ReverseVideo;
        var run = _run ??= new RunBuilder(this);
        run.Begin(visual);
        int bgStart = -1;
        var bgColour = _background;
        for (var x = 0; x < columns; x++)
        {
            ref readonly var cell = ref cells[x];
            if ((cell.Flags & CellFlags.WideTail) != 0) continue;
            var width = (cell.Flags & CellFlags.Wide) != 0 && x + 1 < columns ? 2 : 1;
            var (fore, back) = Colours(cell, reverse);
            // Backgrounds: one rectangle per span of the same colour that isn't the view's own.
            if (bgStart >= 0 && back != bgColour)
            {
                visual.AddBackground(Snap(bgStart), Snap(x), Brush(bgColour));
                bgStart = -1;
            }
            if (bgStart < 0 && back != _background) (bgStart, bgColour) = (x, back);

            var blank = cell.Code is 0 or ' ' || (cell.Flags & CellFlags.Invisible) != 0;
            if ((cell.Flags & (CellFlags.Underline | CellFlags.Strikethrough)) != 0 && (cell.Flags & CellFlags.Invisible) == 0)
            {
                var brush = Brush(fore);
                if ((cell.Flags & CellFlags.Underline) != 0) visual.AddLine(x * _cellWidth, (x + width) * _cellWidth, _underline, brush, _lineThickness);
                if ((cell.Flags & CellFlags.Strikethrough) != 0) visual.AddLine(x * _cellWidth, (x + width) * _cellWidth, _strike, brush, _lineThickness);
            }
            if (blank)
            {
                run.Space(x);
                continue;
            }
            var face = FaceOf(cell.Flags);
            if (cell.Code < TerminalEmulator.ClusterBase) run.Add(x, width, cell.Code, FaceFor(cell.Code, face), fore, null);
            else
            {
                var text = emu.TextOf(cell.Code);
                var first = char.ConvertToUtf32(text, 0);
                run.Add(x, width, first, FaceFor(first, face), fore, text);
            }
        }
        if (bgStart >= 0) visual.AddBackground(Snap(bgStart), Snap(columns), Brush(bgColour));
        run.Flush();
    }

    double Snap(int column) => Math.Round(column * _cellWidth);

    /// <summary>The glyph under the cursor, drawn in the background colour over a block cursor.</summary>
    GlyphRun? CellGlyph(in TerminalCell cell, TerminalEmulator emu, int width)
    {
        var code = cell.Code < TerminalEmulator.ClusterBase ? cell.Code : char.ConvertToUtf32(emu.TextOf(cell.Code), 0);
        if (FaceFor(code, FaceOf(cell.Flags)) is not { } face || !face.CharacterToGlyphMap.TryGetGlyph(code, out var glyph)) return null;
        var chars = char.ConvertFromUtf32(code).AsMemory();
        return new GlyphRun(face, _fontSize, chars, [new GlyphInfo(glyph, 0, width * _cellWidth)], new Point(0, _baseline));
    }

    /// <summary>Collects consecutive cells of one face and colour into a glyph run with fixed cell advances; spaces join a run, gaps of another style end it.</summary>
    sealed class RunBuilder(TerminalView view)
    {
        readonly List<GlyphInfo> _glyphs = [];
        readonly System.Text.StringBuilder _chars = new();
        RowVisual? _visual;
        GlyphTypeface? _face;
        Color _colour;

        public void Begin(RowVisual visual) => _visual = visual;
        int _start = -1, _next, _trailingSpaces;

        public void Space(int x)
        {
            if (_start < 0) return;
            if (x != _next || _face is null || !_face.CharacterToGlyphMap.TryGetGlyph(' ', out var space))
            {
                Flush();
                return;
            }
            _glyphs.Add(new GlyphInfo(space, _chars.Length, view._cellWidth));
            _chars.Append(' ');
            _next = x + 1;
            _trailingSpaces++;
        }

        public void Add(int x, int width, int code, GlyphTypeface? face, Color colour, string? cluster)
        {
            if (face is null) return;
            if (_start >= 0 && (face != _face || colour != _colour || x != _next)) Flush();
            if (_start < 0) (_start, _face, _colour) = (x, face, colour);
            _trailingSpaces = 0;
            _ = face.CharacterToGlyphMap.TryGetGlyph(code, out var glyph);
            var cell = width * view._cellWidth;
            _glyphs.Add(new GlyphInfo(glyph, _chars.Length, cell));
            if (cluster is null) _chars.Append(new System.Text.Rune(code));
            else
            {
                // Combining marks: their own glyphs at no advance, over the base character.
                var first = char.IsSurrogatePair(cluster, 0) ? 2 : 1;
                _chars.Append(cluster, 0, first);
                for (var i = first; i < cluster.Length; i += char.IsSurrogatePair(cluster, i) ? 2 : 1)
                {
                    var mark = char.ConvertToUtf32(cluster, i);
                    // After the base's advance, as unshaped text draws them: mark glyphs are designed to reach back over it.
                    if (face.CharacterToGlyphMap.TryGetGlyph(mark, out var markGlyph)) _glyphs.Add(new GlyphInfo(markGlyph, _chars.Length, 0));
                    _chars.Append(cluster, i, char.IsSurrogatePair(cluster, i) ? 2 : 1);
                }
            }
            _next = x + width;
        }

        public void Flush()
        {
            if (_start >= 0 && _face is not null)
            {
                var count = _glyphs.Count - _trailingSpaces;
                if (count > 0)
                {
                    var chars = _chars.ToString().AsMemory();
                    var glyphs = _glyphs.GetRange(0, count).ToArray();
                    _visual?.AddRun(new GlyphRun(_face, view._fontSize, chars, glyphs, new Point(_start * view._cellWidth, view._baseline)), view.Brush(_colour));
                }
            }
            _glyphs.Clear();
            _chars.Clear();
            (_start, _trailingSpaces, _face) = (-1, 0, null);
        }
    }

    /// <summary>One screen row's drawing, kept until the row's content (or an overlay on it) changes.</summary>
    internal sealed class RowVisual : Control
    {
        readonly TerminalView _owner;

        public RowVisual(TerminalView owner)
        {
            _owner = owner;
            IsHitTestVisible = false; // pointer input goes straight to the terminal
        }

        readonly List<(double X0, double X1, IBrush Brush)> _backgrounds = [];
        readonly List<(GlyphRun Run, IBrush Brush)> _runs = [];
        readonly List<(double X0, double X1, double Y, IBrush Brush, double Thickness)> _lines = [];

        public TerminalRow? Row;
        public int Version = -1;
        public bool Reverse;
        public RowOverlay Overlay = RowOverlay.None;

        public void Clear()
        {
            foreach (var (run, _) in _runs) run.Dispose();
            _runs.Clear();
            _backgrounds.Clear();
            _lines.Clear();
            if (Row is not null || Overlay != RowOverlay.None)
            {
                (Row, Version, Overlay) = (null, -1, RowOverlay.None);
                InvalidateVisual();
            }
        }

        public void AddBackground(double x0, double x1, IBrush brush) => _backgrounds.Add((x0, x1, brush));
        public void AddRun(GlyphRun run, IBrush brush) => _runs.Add((run, brush));
        public void AddLine(double x0, double x1, double y, IBrush brush, double thickness) => _lines.Add((x0, x1, y, brush, thickness));

        /// <summary>Text the row shows, for screen readers and tests.</summary>
        internal int RunCount => _runs.Count;

        public override void Render(DrawingContext context)
        {
            var h = Bounds.Height;
            foreach (var (x0, x1, brush) in _backgrounds) context.FillRectangle(brush, new Rect(x0, 0, x1 - x0, h));
            if (Overlay.MatchFrom >= 0) context.FillRectangle(_owner.Brush(_owner._matchColor), Span(Overlay.MatchFrom, Overlay.MatchTo, h));
            foreach (var (run, brush) in _runs) context.DrawGlyphRun(brush, run);
            foreach (var (x0, x1, y, brush, thickness) in _lines) context.FillRectangle(brush, new Rect(x0, y, x1 - x0, thickness));
            if (Overlay.LinkFrom >= 0)
                context.FillRectangle(_owner.Brush(_owner._foreground), new Rect(Overlay.LinkFrom * _owner._cellWidth, _owner._underline, (Overlay.LinkTo - Overlay.LinkFrom + 1) * _owner._cellWidth, _owner._lineThickness));
            if (Overlay.SelectFrom >= 0) context.FillRectangle(_owner.Brush(_owner._selectionColor), Span(Overlay.SelectFrom, Overlay.SelectTo, h));
        }

        Rect Span(int from, int to, double h) => new(Math.Round(from * _owner._cellWidth), 0, Math.Round((to + 1) * _owner._cellWidth) - Math.Round(from * _owner._cellWidth), h);
    }

    /// <summary>What is drawn over a row's text: selected, find-match and hovered-link columns (inclusive; -1: none).</summary>
    internal readonly record struct RowOverlay(int SelectFrom, int SelectTo, int MatchFrom, int MatchTo, int LinkFrom, int LinkTo)
    {
        public static readonly RowOverlay None = new(-1, -1, -1, -1, -1, -1);
    }

    /// <summary>The cursor: block, underline or bar; hollow while the terminal isn't focused. Blinking changes only its opacity.</summary>
    sealed class CursorVisual : Control
    {
        public CursorShape Shape;
        public bool Focused;
        public IBrush? Brush, TextBrush;
        public GlyphRun? Glyph;

        public CursorVisual() => IsHitTestVisible = false;

        public override void Render(DrawingContext context)
        {
            if (Brush is null) return;
            var (w, h) = (Bounds.Width, Bounds.Height);
            if (!Focused)
            {
                context.DrawRectangle(null, new Pen(Brush, 1), new Rect(0.5, 0.5, w - 1, h - 1));
                return;
            }
            switch (Shape)
            {
                case CursorShape.Bar:
                    context.FillRectangle(Brush, new Rect(0, 0, 2, h));
                    break;
                case CursorShape.Underline:
                    context.FillRectangle(Brush, new Rect(0, h - 2, w, 2));
                    break;
                default:
                    context.FillRectangle(Brush, new Rect(0, 0, w, h));
                    if (Glyph is not null && TextBrush is not null) context.DrawGlyphRun(TextBrush, Glyph);
                    break;
            }
        }
    }
}
