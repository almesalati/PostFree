using System.Globalization;
using System.Text.RegularExpressions;
using TheArtOfDev.HtmlRenderer.Avalonia;
using TheArtOfDev.HtmlRenderer.Core;

namespace PostFree.Desktop.Views;

/// <summary>
/// The page's CSS rewritten into what the renderer (about CSS 2.1) understands, before it parses it: custom properties
/// (<c>var(--x, fallback)</c>) replaced by their values, <c>rem</c> lengths in pixels, flex and grid boxes as blocks (the renderer
/// lays an unknown display out with no height: a flex body showed a blank page), the background and list-style shorthands as the
/// longhands it reads, hsl() and fractional alphas as the rgb()/rgba() it reads, and @font-face rules dropped (it can't use web
/// fonts, and their inline fonts are often most of a page's bytes). HTML5 sectioning elements are blocks (<see cref="BaseCss"/>).
/// </summary>
public sealed partial class HtmlPreview
{
    const double RootFontSize = 16;

    /// <summary>The renderer's default stylesheet plus the HTML5 elements it doesn't know (inline otherwise, which breaks the blocks inside).</summary>
    static readonly CssData BaseCss = HtmlRender.ParseStyleSheet(
        "article, aside, details, dialog, figcaption, figure, footer, header, hgroup, main, nav, section, summary { display: block }"
        + " template { display: none }");

    /// <summary>Adds <paramref name="css"/>'s custom property definitions (<c>--name: value</c>) to <paramref name="vars"/>; later ones win.</summary>
    // NOTE: one global set of custom properties for the page, as if all were set on :root: a property redefined for a selector,
    // inherited or set by a media query takes the last definition's value everywhere. Upgrade: resolve per element with the cascade.
    internal static void CollectVariables(string css, Dictionary<string, string> vars)
    {
        try
        {
            foreach (Match m in CustomProperty().Matches(css)) vars[m.Groups["name"].Value] = m.Groups["value"].Value.Trim();
        }
        catch (RegexMatchTimeoutException) { } // a pathological sheet: its variables stay undefined
    }

    /// <summary>
    /// <paramref name="html"/> with the CSS of its style blocks and attributes rewritten (<see cref="PrepareCss"/>), after adding
    /// their custom properties to <paramref name="vars"/>.
    /// </summary>
    internal static string PrepareHtml(string html, Dictionary<string, string> vars)
    {
        try
        {
            foreach (Match m in CssInHtml().Matches(html)) CollectVariables(m.Groups["css"].Value, vars);
            return CssInHtml().Replace(html, m =>
            {
                var css = m.Groups["css"];
                var at = css.Index - m.Index;
                return string.Concat(m.ValueSpan[..at], PrepareCss(css.Value, vars), m.ValueSpan[(at + css.Length)..]);
            });
        }
        catch (RegexMatchTimeoutException)
        {
            return html; // as it is: the renderer uses the CSS it understands
        }
    }

    /// <summary><paramref name="css"/> in terms the renderer lays out (see the class summary); <paramref name="vars"/> from <see cref="CollectVariables"/>.</summary>
    internal static string PrepareCss(string css, IReadOnlyDictionary<string, string> vars) => PrepareCss(css, vars, 0);

    static string PrepareCss(string css, IReadOnlyDictionary<string, string> vars, int depth)
    {
        if (depth > 8) return ""; // a variable defined in terms of itself
        try
        {
            return CssFix().Replace(css, m =>
            {
                if (m.Groups["name"].Success)
                    return vars.TryGetValue(m.Groups["name"].Value, out var value) ? PrepareCss(value, vars, depth + 1)
                        : m.Groups["fallback"].Success ? PrepareCss(m.Groups["fallback"].Value.Trim(), vars, depth + 1)
                        : ""; // undefined: the declaration is dropped, as a browser ignores it
                if (m.Groups["rem"].Success)
                    return (double.Parse(m.Groups["rem"].ValueSpan, CultureInfo.InvariantCulture) * RootFontSize).ToString("0.##", CultureInfo.InvariantCulture) + "px";
                if (m.Groups["fn"].Success) return Color(m.Groups["fn"].Value, m.Groups["args"].Value) ?? m.Value;
                if (m.Groups["bg"].Success) return Background(PrepareCss(m.Groups["bg"].Value, vars, depth + 1), m.Groups["imp"].Success ? " !important" : "");
                if (m.Groups["display"].Success) return m.Groups["inline"].Success ? "display: inline-block" : "display: block";
                if (m.Groups["list"].Success) return "list-style-type: none";
                return ""; // @font-face
            });
        }
        catch (RegexMatchTimeoutException)
        {
            return css;
        }
    }

    /// <summary>The background shorthand (which the renderer ignores) as the longhands it reads: color, image and repeat.</summary>
    // NOTE: positions, sizes, gradients and layered backgrounds are dropped. Upgrade: map background-position and -size too.
    static string Background(string value, string important)
    {
        string? color = null, image = null, repeat = null;
        foreach (Match token in CssToken().Matches(value))
        {
            var t = token.Value;
            if (t.StartsWith("url(", StringComparison.OrdinalIgnoreCase)) image ??= t;
            else if (t is "repeat" or "no-repeat" or "repeat-x" or "repeat-y") repeat ??= t;
            else if (t[0] == '#' || t.StartsWith("rgb", StringComparison.OrdinalIgnoreCase)
                     || char.IsLetter(t[0]) && !t.Contains('(') && !BackgroundKeywords.Contains(t)) color ??= t;
        }
        List<string> longhands = [];
        if (color is not null) longhands.Add($"background-color: {color}{important}");
        if (image is not null) longhands.Add($"background-image: {image}{important}");
        if (repeat is not null) longhands.Add($"background-repeat: {repeat}{important}");
        return string.Join("; ", longhands);
    }

    static readonly HashSet<string> BackgroundKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "top", "bottom", "left", "right", "center", "scroll", "fixed", "local", "border-box", "padding-box", "content-box",
        "cover", "contain", "auto", "space", "round", "initial", "inherit", "unset",
    };

    /// <summary>
    /// rgb(), rgba(), hsl() or hsla() as the renderer reads a color: comma-separated channels and an alpha from 0 to 255 (it takes
    /// rgba(0, 0, 0, 0.5) as fully transparent, and hsl() not at all); null when <paramref name="args"/> isn't a plain color.
    /// </summary>
    internal static string? Color(string fn, string args)
    {
        var parts = args.Split([',', ' ', '/', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 3 or > 4) return null;
        var alpha = 1d;
        if (parts.Length == 4 && !TryNumber(parts[3], 1, out alpha)) return null;
        double r, g, b;
        if (fn[0] is 'h' or 'H')
        {
            if (!TryNumber(parts[0].Replace("deg", "", StringComparison.OrdinalIgnoreCase), 360, out var h)
                || !TryNumber(parts[1], 1, out var s) || !TryNumber(parts[2], 1, out var l)) return null;
            h = (h % 360 + 360) % 360 / 60;
            var c = (1 - Math.Abs(2 * l - 1)) * s;
            var x = c * (1 - Math.Abs(h % 2 - 1));
            (r, g, b) = h switch { < 1 => (c, x, 0d), < 2 => (x, c, 0d), < 3 => (0d, c, x), < 4 => (0d, x, c), < 5 => (x, 0d, c), _ => (c, 0d, x) };
            var m = l - c / 2;
            (r, g, b) = ((r + m) * 255, (g + m) * 255, (b + m) * 255);
        }
        else if (!TryNumber(parts[0], 255, out r) || !TryNumber(parts[1], 255, out g) || !TryNumber(parts[2], 255, out b)) return null;
        return alpha >= 1 ? $"rgb({Byte(r)}, {Byte(g)}, {Byte(b)})" : $"rgba({Byte(r)}, {Byte(g)}, {Byte(b)}, {Byte(alpha * 255)})";

        static int Byte(double v) => (int)Math.Round(Math.Clamp(v, 0, 255));
    }

    /// <summary>A number, or a percentage of <paramref name="full"/>.</summary>
    static bool TryNumber(string text, double full, out double value)
    {
        var percent = text.EndsWith('%');
        var ok = double.TryParse(percent ? text.AsSpan(0, text.Length - 1) : text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        if (percent) value = value / 100 * full;
        return ok;
    }

    // Bounded quantifiers, or alternatives that can't overlap, and a match timeout: a hostile page can't keep a pool thread busy.
    [GeneratedRegex(@"<style\b[^>]{0,1024}>(?<css>.*?)</style\s*>|\sstyle\s*=\s*(?:""(?<css>[^""]{0,65536})""|'(?<css>[^']{0,65536})')",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CssInHtml();

    [GeneratedRegex(@"(?<![\w-])(?<name>--[\w-]{1,256})\s*:(?<value>[^;{}]{0,4096})", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CustomProperty();

    // NOTE: flex and grid boxes become blocks (inline-flex and inline-grid inline blocks): a column layout reads as in a browser,
    // a row's items stack instead of sitting side by side, and centring by align-items or justify-content is lost. Upgrade: a
    // browser engine, or laying a flex row's children out as inline blocks.
    [GeneratedRegex("""
        @font-face\s*\{[^}]*\}
        | (?<![\w-])background\s*:(?<bg>(?:[^;{}()!]|\((?:[^()]|\([^()]*\))*\))*)(?<imp>\s*!\s*important)?
        | (?<display>(?<![\w-])display\s*:\s*(?<inline>inline-)?(?:flex|grid)\b)
        | (?<list>(?<![\w-])list-style\s*:\s*none\b)
        | var\(\s*(?<name>--[\w-]{1,256})\s*(?:,(?<fallback>[^()]{0,1024}(?:\([^()]{0,1024}\)[^()]{0,1024}){0,8}))?\)
        | (?<![\w-])(?<fn>rgba?|hsla?)\((?<args>[^()]{0,256})\)
        | (?<![\w.+/-])(?<rem>\d{0,8}\.?\d{1,8})rem\b
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CssFix();

    /// <summary>A background shorthand's parts: url(…), another function, or a word.</summary>
    [GeneratedRegex(@"url\([^)]*\)|[\w-]+\([^()]*\)|[^\s,/()]+", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CssToken();
}
