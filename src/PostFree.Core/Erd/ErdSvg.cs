using System.Globalization;
using System.Net;
using System.Text;

namespace PostFree.Core.Erd;

/// <summary>
/// Crow's foot notation at both ends of a relationship, as line segments and circles in canvas coordinates (the canvas and the
/// SVG export draw the same marks). The referencing end: a crow's foot (many) or a bar (one-to-one), with a circle (zero or…).
/// The referenced end: two bars (exactly one) or a circle and a bar (zero or one, a nullable foreign key).
/// </summary>
public static class ErdNotation
{
    public const double Spread = 6, Foot = 12, CircleRadius = 3.5;

    public static void Marks(ErdEdge e, List<(ErdPoint A, ErdPoint B)> lines, List<(ErdPoint Center, double Radius)> circles)
    {
        lines.Clear();
        circles.Clear();
        if (e.Points.Length < 2) return;
        // Referencing end.
        var p = e.Points[0];
        var d = e.FromRight ? 1 : -1;
        if (e.OneToOne) Bar(p, d, 10, lines);
        else
        {
            var tip = new ErdPoint(p.X + d * Foot, p.Y);
            lines.Add((new(p.X, p.Y - Spread), tip));
            lines.Add((new(p.X, p.Y + Spread), tip));
            lines.Add((p, tip));
        }
        circles.Add((new(p.X + d * (Foot + 5 + CircleRadius), p.Y), CircleRadius));
        // Referenced end.
        var q = e.Points[^1];
        var r = e.ToRight ? 1 : -1;
        Bar(q, r, 7, lines);
        if (e.Optional) circles.Add((new(q.X + r * (13 + CircleRadius), q.Y), CircleRadius));
        else Bar(q, r, 12, lines);
    }

    static void Bar(ErdPoint p, int d, double at, List<(ErdPoint, ErdPoint)> lines) =>
        lines.Add((new(p.X + d * at, p.Y - Spread), new(p.X + d * at, p.Y + Spread)));
}

/// <summary>The colours of an exported drawing (the canvas's theme, resolved by the caller): #rrggbb strings.</summary>
public sealed record ErdSvgColors(string Background, string Box, string Stroke, string Text, string Secondary, string Line, string Note,
    IReadOnlyDictionary<string, string> Palette, IReadOnlyList<string> SchemaColors);

/// <summary>The whole diagram (visible schemas) as a standalone SVG document: areas, relationships, tables with their columns, notes.</summary>
public static class ErdSvg
{
    public static string Write(ErdScene scene, ErdDiagram diagram, ErdSvgColors colors)
    {
        var bounds = scene.Extent;
        foreach (var a in diagram.Areas) bounds = bounds.Union(new ErdRect(a.X, a.Y, a.Width, a.Height));
        foreach (var n in diagram.Notes) bounds = bounds.Union(new ErdRect(n.X, n.Y, n.Width, n.Height));
        bounds = bounds.Inflate(24);
        var sb = new StringBuilder();
        sb.Append(Invariant($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"{bounds.X} {bounds.Y} {bounds.Width} {bounds.Height}\" width=\"{bounds.Width}\" height=\"{bounds.Height}\" font-family=\"Segoe UI, Inter, Helvetica, Arial, sans-serif\" font-size=\"12\">\n"));
        sb.Append(Invariant($"<rect x=\"{bounds.X}\" y=\"{bounds.Y}\" width=\"{bounds.Width}\" height=\"{bounds.Height}\" fill=\"{colors.Background}\"/>\n"));
        foreach (var a in diagram.Areas)
        {
            var c = Tint(colors, a.Color, -1);
            sb.Append(Invariant($"<rect x=\"{a.X}\" y=\"{a.Y}\" width=\"{a.Width}\" height=\"{a.Height}\" rx=\"10\" fill=\"{c}\" fill-opacity=\"0.08\" stroke=\"{c}\" stroke-opacity=\"0.5\"/>\n"));
            sb.Append(Invariant($"<text x=\"{a.X + 12}\" y=\"{a.Y + 20}\" font-weight=\"600\" fill=\"{c}\">{Esc(a.Title)}</text>\n"));
        }
        List<(ErdPoint A, ErdPoint B)> lines = [];
        List<(ErdPoint Center, double Radius)> circles = [];
        foreach (var e in scene.Edges)
        {
            if (e.Points.Length < 2 || e.From.Hidden || e.To.Hidden) continue;
            sb.Append("<polyline fill=\"none\" stroke=\"").Append(colors.Line).Append("\" stroke-width=\"1.4\" points=\"");
            foreach (var p in e.Points) sb.Append(Invariant($"{p.X},{p.Y} "));
            sb.Append("\"/>\n");
            ErdNotation.Marks(e, lines, circles);
            foreach (var (a, b) in lines) sb.Append(Invariant($"<line x1=\"{a.X}\" y1=\"{a.Y}\" x2=\"{b.X}\" y2=\"{b.Y}\" stroke=\"{colors.Line}\" stroke-width=\"1.4\"/>\n"));
            foreach (var (c, r) in circles) sb.Append(Invariant($"<circle cx=\"{c.X}\" cy=\"{c.Y}\" r=\"{r}\" fill=\"{colors.Background}\" stroke=\"{colors.Line}\" stroke-width=\"1.4\"/>\n"));
        }
        foreach (var n in scene.Nodes)
        {
            if (n.Hidden) continue;
            var tint = diagram.ColorBy == ErdColorBy.Table ? Tint(colors, n.Color, -1) : Tint(colors, null, n.SchemaIndex);
            sb.Append(Invariant($"<g><rect x=\"{n.X}\" y=\"{n.Y}\" width=\"{n.Width}\" height=\"{n.Height}\" rx=\"6\" fill=\"{colors.Box}\" stroke=\"{colors.Stroke}\"/>\n"));
            sb.Append(Invariant($"<rect x=\"{n.X}\" y=\"{n.Y}\" width=\"{n.Width}\" height=\"{ErdMetrics.Header}\" rx=\"6\" fill=\"{tint}\" fill-opacity=\"0.18\"/>\n"));
            sb.Append(Invariant($"<rect x=\"{n.X}\" y=\"{n.Y}\" width=\"{n.Width}\" height=\"3\" fill=\"{tint}\"/>\n"));
            sb.Append(Invariant($"<text x=\"{n.X + 10}\" y=\"{n.Y + 20}\" font-weight=\"600\" fill=\"{colors.Text}\">{Esc(n.Table.Name)}</text>\n"));
            var fks = n.Table.ForeignKeys.SelectMany(f => f.Columns).ToHashSet();
            for (var i = 0; i < n.Rows.Count; i++)
            {
                var c = n.Rows[i];
                var y = n.Y + ErdMetrics.Header + i * ErdMetrics.Row + 14;
                var mark = c.PrimaryKey ? "PK " : fks.Contains(c.Name) ? "FK " : "";
                sb.Append(Invariant($"<text x=\"{n.X + 10}\" y=\"{y}\" fill=\"{colors.Text}\"{(c.PrimaryKey ? " font-weight=\"600\"" : "")}>{Esc(mark + c.Name)}</text>"));
                sb.Append(Invariant($"<text x=\"{n.Right() - 10}\" y=\"{y}\" text-anchor=\"end\" fill=\"{colors.Secondary}\">{Esc(c.Type + (c.Nullable ? "" : " *"))}</text>\n"));
            }
            sb.Append("</g>\n");
        }
        foreach (var note in diagram.Notes)
        {
            sb.Append(Invariant($"<rect x=\"{note.X}\" y=\"{note.Y}\" width=\"{note.Width}\" height=\"{note.Height}\" rx=\"4\" fill=\"{colors.Note}\" stroke=\"{colors.Stroke}\"/>\n"));
            var line = 0;
            foreach (var text in note.Text.Split('\n'))
                sb.Append(Invariant($"<text x=\"{note.X + 10}\" y=\"{note.Y + 20 + 16 * line++}\" fill=\"{colors.Text}\">{Esc(text)}</text>\n"));
        }
        sb.Append("</svg>\n");
        return sb.ToString();
    }

    static double Right(this ErdNode n) => n.X + n.Width;

    /// <summary>A table's or area's colour: its own palette colour, else its schema's, else the line colour.</summary>
    public static string Tint(ErdSvgColors colors, string? color, int schema) =>
        color is { Length: > 0 } && colors.Palette.TryGetValue(color, out var c) ? c
        : schema >= 0 && colors.SchemaColors.Count > 0 ? colors.SchemaColors[schema % colors.SchemaColors.Count] : colors.Line;

    static string Esc(string s) => WebUtility.HtmlEncode(s);

    static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
