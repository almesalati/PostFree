using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Preview body view, picked by <see cref="Kind"/> (Content-Type, else the body's first bytes: <see cref="ContentSniffer"/>).
/// Images decode off the UI thread; HTML renders in-app without scripts (the view's HtmlPreview lays it out and loads its images
/// and stylesheets off the UI thread, zoomed by <see cref="PreviewZoom"/>); PDFs render page by page in the view's PdfView; SVG and other binary bodies offer the default app instead.
/// </summary>
public sealed partial class ResponseViewModel
{
    /// <summary>Over this, HTML isn't rendered in-app (layout takes about a second per MB, on the pool): Open in browser.</summary>
    public const int MaxHtmlPreview = 4 * 1024 * 1024;

    /// <summary>HTML preview zoom (Preview and Visualize): limits and the step of the buttons and keys.</summary>
    public const double MinZoom = 0.25, MaxZoom = 4, ZoomStep = 1.25;

    /// <summary>The last zoom picked: the next response's preview opens at it too.</summary>
    static double _lastZoom = 1;
    bool _previewStarted;

    /// <summary>Zoom of the HTML preview (1 = 100%), two-way with the view's HtmlPreview (Ctrl+wheel, Ctrl+= / Ctrl+- / Ctrl+0).</summary>
    [ObservableProperty] public partial double PreviewZoom { get; set; } = _lastZoom;
    public string ZoomText => (PreviewZoom * 100).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%";
    partial void OnPreviewZoomChanged(double value)
    {
        _lastZoom = value;
        OnPropertyChanged(nameof(ZoomText));
    }

    [RelayCommand] void ZoomIn() => PreviewZoom = Math.Min(MaxZoom, PreviewZoom * ZoomStep);
    [RelayCommand] void ZoomOut() => PreviewZoom = Math.Max(MinZoom, PreviewZoom / ZoomStep);
    [RelayCommand] void ZoomReset() => PreviewZoom = 1;

    /// <summary>What the body is: picks the Preview view, the Pretty highlighting and the file extension for Save / Open.</summary>
    public BodyKind Kind { get; }
    public bool CanPreview => Kind is BodyKind.Image or BodyKind.Svg or BodyKind.Html or BodyKind.Pdf or BodyKind.Binary;
    public bool IsPdf => Kind == BodyKind.Pdf;
    public bool IsBinary => Kind == BodyKind.Binary;
    /// <summary>The Preview tab's tooltip line: the detected kind and the header it came with.</summary>
    public string KindDetails => $"Detected: {ContentSniffer.Describe(Kind)} (Content-Type: {(string.IsNullOrWhiteSpace(Data?.ContentType) ? "none" : Data.ContentType)})";
    public string OpenExternalLabel => Kind is BodyKind.Html or BodyKind.Svg ? "Open in browser" : "Open externally";
    /// <summary>The PDF for the view's page renderer.</summary>
    public byte[]? PdfBody => IsPdf ? Data?.Body : null;
    /// <summary>Relative image URLs and links in an HTML preview resolve against it.</summary>
    public string? RequestUrl => Data?.RequestUrl;

    /// <summary>Decoded image (image responses): the app's image type, from <see cref="Ui.DecodeImage"/>. Reading it starts the preview.</summary>
    public object? PreviewImage
    {
        get
        {
            if (!_previewStarted) _ = BuildPreviewAsync();
            return field;
        }
        private set => SetProperty(ref field, value);
    }

    /// <summary>HTML for the in-app renderer: the body without scripts and frames. Reading it starts the preview.</summary>
    public string? PreviewHtml
    {
        get
        {
            if (!_previewStarted) _ = BuildPreviewAsync();
            return field;
        }
        private set => SetProperty(ref field, value);
    }

    [ObservableProperty] public partial string PreviewMessage { get; private set; } = "";

    /// <summary>Images and PDFs open in Preview; other bodies in the view last picked on one of them (Preview only if it applies).</summary>
    static int InitialView(BodyKind kind) =>
        kind is BodyKind.Image or BodyKind.Pdf ? _lastPreviewView
        : _lastBodyView == PreviewView && kind is not (BodyKind.Svg or BodyKind.Html or BodyKind.Binary) ? PrettyView
        : _lastBodyView;

    async Task BuildPreviewAsync()
    {
        _previewStarted = true;
        if (Data is not { } data) return;
        switch (Kind)
        {
            case BodyKind.Image:
                try
                {
                    var (image, width, height) = await Task.Run(() => Ui.DecodeImage(data.Body));
                    PreviewImage = image;
                    PreviewMessage = $"{width} × {height}";
                }
                catch (Exception ex) when (ex is NotSupportedException or FormatException or IOException or ArgumentException)
                {
                    PreviewMessage = "Can't decode this image: " + ex.Message;
                }
                break;
            case BodyKind.Html when data.Body.Length > MaxHtmlPreview:
                PreviewMessage = $"Large page ({FormatSize(data.Body.Length)}): open it in the browser.";
                break;
            case BodyKind.Html:
                var raw = _raw;
                PreviewHtml = await Task.Run(() => WithoutScripts().Replace(raw, ""));
                PreviewMessage = "Rendered without scripts; only images and stylesheets load from the network.";
                break;
            case BodyKind.Svg:
                PreviewMessage = "SVG isn't drawn here: open it in the browser. Pretty shows the markup.";
                break;
            case BodyKind.Binary:
                PreviewMessage = $"{ContentSniffer.Describe(Kind)}, {FormatSize(data.Body.Length)}. Save it to a file or open it with its default app.";
                break;
            case BodyKind.Pdf:
                break; // the page viewer shows the page count
            default:
                PreviewMessage = $"Nothing to preview: the body is {ContentSniffer.Describe(Kind)}.";
                break;
        }
    }

    // NOTE: a regex, not an HTML parser: enough to keep script source from showing as text (the renderer runs none) and to keep
    // frames from loading (the renderer fetches video thumbnails for them on its own).
    [GeneratedRegex(@"<(script|iframe|frame|object|embed)\b[^>]*>.*?</\1\s*>|<(script|iframe|frame|embed)\b[^>]*/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex WithoutScripts();

    /// <summary>The page as the browser gets it: a &lt;base&gt; for the request URL so its relative styles, scripts and images resolve.</summary>
    static string ForBrowser(string html, string? requestUrl)
    {
        if (requestUrl is null || html.Contains("<base", StringComparison.OrdinalIgnoreCase)) return html;
        var tag = $"<base href=\"{WebUtility.HtmlEncode(requestUrl)}\">";
        var head = HeadTag().Match(html);
        return head.Success ? html.Insert(head.Index + head.Length, tag) : tag + html;
    }

    [GeneratedRegex(@"<head\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadTag();
}
