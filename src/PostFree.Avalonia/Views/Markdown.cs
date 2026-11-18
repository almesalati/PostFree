using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Markdig;

namespace PostFree.Desktop.Views;

/// <summary>
/// <c>views:Markdown.Source</c> on an <see cref="HtmlPreview"/>: shows the Markdown as a page in the control's theme (text, link and
/// border colours), drawn again when the theme changes. CommonMark plus tables, task lists and the other Markdig extensions; raw HTML
/// is shown as text.
/// </summary>
public static class Markdown
{
    static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build();

    public static readonly AttachedProperty<string?> SourceProperty =
        AvaloniaProperty.RegisterAttached<HtmlPreview, string?>("Source", typeof(Markdown));

    public static string? GetSource(HtmlPreview preview) => preview.GetValue(SourceProperty);
    public static void SetSource(HtmlPreview preview, string? value) => preview.SetValue(SourceProperty, value);

    static Markdown()
    {
        SourceProperty.Changed.AddClassHandler<HtmlPreview>((preview, _) => Render(preview));
        ThemeVariantScope.ActualThemeVariantProperty.Changed.AddClassHandler<HtmlPreview>((preview, _) =>
        {
            if (GetSource(preview) is not null) Render(preview);
        });
    }

    static void Render(HtmlPreview preview) => preview.Html = ToHtml(GetSource(preview), preview);

    /// <summary>The page for <paramref name="markdown"/> in <paramref name="themed"/>'s theme; null when there's none.</summary>
    internal static string? ToHtml(string? markdown, Control themed)
    {
        if (string.IsNullOrEmpty(markdown)) return null;
        Color Find(string key) => themed.TryFindResource(key, themed.ActualThemeVariant, out var v)
            ? v switch { ISolidColorBrush b => b.Color, Color c => c, _ => Colors.Gray }
            : Colors.Gray;
        // The renderer ignores a border's alpha: every colour is made opaque over the theme's base background.
        var under = Find("SolidBackgroundFillColorBaseBrush");
        string Css(string key)
        {
            var c = Find(key);
            var a = c.A / 255.0;
            int Mix(byte over, byte back) => (int)Math.Round(over * a + back * (1 - a));
            return $"#{Mix(c.R, under.R):X2}{Mix(c.G, under.G):X2}{Mix(c.B, under.B):X2}"; // hex: rgb() in a border shorthand is misread
        }
        var (text, secondary, link, line, fill) = (Css("TextFillColorPrimaryBrush"), Css("TextFillColorSecondaryBrush"),
            Css("AccentTextFillColorPrimaryBrush"), Css("TextFillColorDisabledBrush"), Css("ControlStrokeColorDefaultBrush"));
        return $$"""
            <html><head><style>
            body { margin: 0; color: {{text}}; font-size: 10.5pt; }
            a { color: {{link}}; }
            h1, h2 { border-bottom: 1px solid {{fill}}; padding-bottom: 4px; }
            code, pre { font-family: Consolas, Menlo, monospace; background-color: {{fill}}; }
            pre { padding: 8px; }
            blockquote { margin-left: 0; padding-left: 12px; border-left: 3px solid {{line}}; color: {{secondary}}; }
            table { border-collapse: collapse; }
            th, td { border: 1px solid {{line}}; padding: 4px 8px; }
            hr { border: 0; border-top: 1px solid {{fill}}; }
            </style></head><body>{{Markdig.Markdown.ToHtml(markdown, Pipeline)}}</body></html>
            """;
    }
}
