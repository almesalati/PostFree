using PostFree.Core.Erd;
using SkiaSharp;

namespace PostFree.Desktop.Views;

/// <summary>
/// The whole diagram (visible schemas) as a PNG, drawn with SkiaSharp on any thread: the same picture as <see cref="ErdSvg"/>,
/// at most 8192 px on its longer side.
/// </summary>
// NOTE: text is drawn with one typeface and no per-character font fallback, so names in scripts the interface font lacks show
// as boxes; SKShaper (HarfBuzzSharp) with SKFontManager.MatchCharacter is the upgrade.
public static class ErdPng
{
    public static byte[] Write(ErdScene scene, ErdDiagram diagram, ErdSvgColors colors, string? fontFamily)
    {
        var bounds = Bounds(scene, diagram);
        var scale = Scale(bounds);
        using var surface = SKSurface.Create(new SKImageInfo(
            Math.Max(1, (int)Math.Ceiling(bounds.Width * scale)), Math.Max(1, (int)Math.Ceiling(bounds.Height * scale)), SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(Color(colors.Background));
        canvas.Scale((float)scale);
        canvas.Translate(-(float)bounds.X, -(float)bounds.Y);

        using var face = SKFontManager.Default.MatchFamily(fontFamily) ?? SKTypeface.Default;
        using var boldFace = SKFontManager.Default.MatchFamily(fontFamily, SKFontStyle.Bold) ?? face;
        using var font = new SKFont(face, 12) { Subpixel = true, Edging = SKFontEdging.Antialias };
        using var strong = new SKFont(boldFace, 12) { Subpixel = true, Edging = SKFontEdging.Antialias };
        using var fill = new SKPaint { IsAntialias = true };
        using var line = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f, Color = Color(colors.Line) };
        using var outline = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1, Color = Color(colors.Stroke) };

        foreach (var a in diagram.Areas)
        {
            var c = Color(Tint(colors, a.Color, -1));
            var r = Rect(a.X, a.Y, a.Width, a.Height);
            Fill(canvas, fill, c.WithAlpha(20), r, 10);
            using (var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1, Color = c.WithAlpha(128) })
                canvas.DrawRoundRect(r, 10, 10, stroke);
            fill.Color = c;
            canvas.DrawText(a.Title, (float)a.X + 12, (float)a.Y + 20, SKTextAlign.Left, strong, fill);
        }

        List<(ErdPoint A, ErdPoint B)> marks = [];
        List<(ErdPoint Center, double Radius)> circles = [];
        using var path = new SKPath();
        foreach (var e in scene.Edges)
        {
            if (e.Points.Length < 2 || e.From.Hidden || e.To.Hidden) continue;
            path.Reset();
            path.MoveTo((float)e.Points[0].X, (float)e.Points[0].Y);
            for (var i = 1; i < e.Points.Length; i++) path.LineTo((float)e.Points[i].X, (float)e.Points[i].Y);
            canvas.DrawPath(path, line);
            ErdNotation.Marks(e, marks, circles);
            foreach (var (a, b) in marks) canvas.DrawLine((float)a.X, (float)a.Y, (float)b.X, (float)b.Y, line);
            foreach (var (c, r) in circles)
            {
                fill.Color = Color(colors.Background);
                canvas.DrawCircle((float)c.X, (float)c.Y, (float)r, fill);
                canvas.DrawCircle((float)c.X, (float)c.Y, (float)r, line);
            }
        }

        var text = Color(colors.Text);
        var secondary = Color(colors.Secondary);
        foreach (var n in scene.Nodes)
        {
            if (n.Hidden) continue;
            var tint = Color(diagram.ColorBy == ErdColorBy.Table ? Tint(colors, n.Color, -1) : Tint(colors, null, n.SchemaIndex));
            var box = Rect(n.X, n.Y, n.Width, n.Height);
            canvas.Save();
            canvas.ClipRoundRect(new SKRoundRect(box, 6), antialias: true);
            Fill(canvas, fill, Color(colors.Box), box, 0);
            Fill(canvas, fill, tint.WithAlpha(46), Rect(n.X, n.Y, n.Width, ErdMetrics.Header), 0);
            Fill(canvas, fill, tint, Rect(n.X, n.Y, n.Width, 3), 0);
            fill.Color = text;
            canvas.DrawText(n.Table.Name, (float)n.X + 10, (float)n.Y + 20, SKTextAlign.Left, strong, fill);
            var fks = n.Table.ForeignKeys.SelectMany(f => f.Columns).ToHashSet();
            for (var i = 0; i < n.Rows.Count; i++)
            {
                var c = n.Rows[i];
                var y = (float)(n.Y + ErdMetrics.Header + i * ErdMetrics.Row + 14);
                var mark = c.PrimaryKey ? "PK " : fks.Contains(c.Name) ? "FK " : "";
                fill.Color = text;
                canvas.DrawText(mark + c.Name, (float)n.X + 10, y, SKTextAlign.Left, c.PrimaryKey ? strong : font, fill);
                fill.Color = secondary;
                canvas.DrawText(c.Type + (c.Nullable ? "" : " *"), (float)(n.X + n.Width) - 10, y, SKTextAlign.Right, font, fill);
            }
            canvas.Restore();
            canvas.DrawRoundRect(box, 6, 6, outline);
        }

        foreach (var note in diagram.Notes)
        {
            var r = Rect(note.X, note.Y, note.Width, note.Height);
            Fill(canvas, fill, Color(colors.Note), r, 4);
            canvas.DrawRoundRect(r, 4, 4, outline);
            canvas.Save();
            canvas.ClipRect(r);
            fill.Color = text;
            var row = 0;
            foreach (var s in note.Text.Split('\n')) canvas.DrawText(s, (float)note.X + 10, (float)note.Y + 20 + 16 * row++, SKTextAlign.Left, font, fill);
            canvas.Restore();
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>The drawn area in canvas coordinates: tables, areas and notes with a margin.</summary>
    public static ErdRect Bounds(ErdScene scene, ErdDiagram diagram)
    {
        var bounds = scene.Extent;
        foreach (var a in diagram.Areas) bounds = bounds.Union(new ErdRect(a.X, a.Y, a.Width, a.Height));
        foreach (var n in diagram.Notes) bounds = bounds.Union(new ErdRect(n.X, n.Y, n.Width, n.Height));
        return bounds.Inflate(24);
    }

    /// <summary>Pixels per canvas unit: 2, or less so the longer side stays within 8192 px.</summary>
    public static double Scale(ErdRect bounds) => Math.Min(2, 8192 / Math.Max(1, Math.Max(bounds.Width, bounds.Height)));

    static void Fill(SKCanvas canvas, SKPaint paint, SKColor color, SKRect r, float radius)
    {
        paint.Color = color;
        if (radius > 0) canvas.DrawRoundRect(r, radius, radius, paint);
        else canvas.DrawRect(r, paint);
    }

    static SKRect Rect(double x, double y, double w, double h) => SKRect.Create((float)x, (float)y, (float)w, (float)h);

    static SKColor Color(string hex) => SKColor.TryParse(hex, out var c) ? c : SKColors.Gray;

    static string Tint(ErdSvgColors colors, string? color, int schema) => ErdSvg.Tint(colors, color, schema);
}
