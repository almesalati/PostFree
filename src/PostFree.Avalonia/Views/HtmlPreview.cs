using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TheArtOfDev.HtmlRenderer.Avalonia;
using TheArtOfDev.HtmlRenderer.Core.Entities;

namespace PostFree.Desktop.Views;

/// <summary>
/// HTML preview of a response, drawn by the managed HTML/CSS renderer, which runs no script. Put it in a ScrollViewer.
/// The page is parsed and laid out on the thread pool into a new renderer container, which then replaces the shown one on the UI
/// thread; painting covers only the visible part. Network access is images only: http(s) image URLs, relative ones resolved
/// against <see cref="BaseUrl"/> (the request URL), are downloaded and decoded off the UI thread with a size and count cap, without
/// the workspace's cookies or auth, and the page is laid out again once they arrive. Stylesheets and file: URLs are not loaded;
/// links open in the browser.
/// </summary>
public sealed class HtmlPreview : Control
{
    const int MaxImageBytes = 5 * 1024 * 1024, MaxImages = 64, MaxInlineImage = 512 * 1024;

    // NOTE: its own client, so a page's images never carry the workspace's cookies, auth or proxy settings.
    static readonly HttpClient Http = new(new SocketsHttpHandler { UseCookies = false, AutomaticDecompression = System.Net.DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", PostFree.Core.Http.HttpEngine.DefaultUserAgent } },
    };
    static readonly SemaphoreSlim Downloads = new(4);

    public static readonly StyledProperty<string?> HtmlProperty = AvaloniaProperty.Register<HtmlPreview, string?>(nameof(Html));
    public static readonly StyledProperty<string?> BaseUrlProperty = AvaloniaProperty.Register<HtmlPreview, string?>(nameof(BaseUrl));

    /// <summary>The laid-out page being shown (UI thread only); layouts build a new one.</summary>
    HtmlContainer? _shown;
    double _laidOutWidth;
    Rect _viewport;
    bool _layoutRunning, _layoutAgain, _relayoutQueued;
    /// <summary>Per page (<see cref="Html"/> value); read by layouts on the pool.</summary>
    Page _page = new(null);

    sealed class Page(Uri? baseUrl)
    {
        public readonly Uri? BaseUrl = baseUrl;
        public readonly CancellationTokenSource Cancel = new();
        /// <summary>Downloaded images by URL (null: pending or failed); lock it.</summary>
        // NOTE: the bitmaps are left to the GC with the page (a new page or response replaces it): the containers that may still
        // paint them are swapped asynchronously. At most MaxImages × MaxImageBytes per page.
        public readonly Dictionary<string, Bitmap?> Images = [];
    }

    static HtmlPreview() => FocusableProperty.OverrideDefaultValue<HtmlPreview>(true); // Ctrl+C / Ctrl+A on the selection

    public HtmlPreview()
    {
        EffectiveViewportChanged += (_, e) =>
        {
            _viewport = e.EffectiveViewport;
            if (Math.Abs(_viewport.Width - _laidOutWidth) > 1) ScheduleLayout();
            InvalidateVisual(); // paint the part scrolled into view
        };
        PointerMoved += (_, e) => _shown?.HandleMouseMove(this, e.GetPosition(this));
        PointerExited += (_, _) => _shown?.HandleMouseLeave(this);
        PointerPressed += (_, e) => _shown?.HandleLeftMouseDown(this, e);
        PointerReleased += (_, e) => _shown?.HandleLeftMouseUp(this, e);
        DoubleTapped += (_, e) => _shown?.HandleMouseDoubleClick(this, e);
        KeyDown += (_, e) => _shown?.HandleKeyDown(this, e);
    }

    public string? Html
    {
        get => GetValue(HtmlProperty);
        set => SetValue(HtmlProperty, value);
    }

    public string? BaseUrl
    {
        get => GetValue(BaseUrlProperty);
        set => SetValue(BaseUrlProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != HtmlProperty && change.Property != BaseUrlProperty) return;
        _page.Cancel.Cancel(); // its downloads; its bitmaps go with the container that shows them
        _page = new(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var root) ? root : null);
        Show(null, 0); // not the previous page while the new one is laid out
        ScheduleLayout();
    }

    // ---- Layout (pool) ----

    void ScheduleLayout()
    {
        if (_layoutRunning) _layoutAgain = true;
        else _ = LayoutAsync();
    }

    async Task LayoutAsync()
    {
        _layoutRunning = true;
        try
        {
            do
            {
                _layoutAgain = false;
                var (html, width, page) = (Html, _viewport.Width, _page);
                if (html is null || width < 1)
                {
                    Show(null, 0);
                    continue;
                }
                var t = Perf.Now;
                var container = await Task.Run(() => Build(html, width, page));
                if (page != _page) container.Dispose();
                else
                {
                    Show(container, width);
                    Perf.Log($"html preview laid out ({html.Length / 1024} KB)", t);
                }
            } while (_layoutAgain);
        }
        finally { _layoutRunning = false; }
    }

    /// <summary>Parses and lays out <paramref name="html"/> at <paramref name="width"/> (any thread): only images already downloaded show.</summary>
    HtmlContainer Build(string html, double width, Page page)
    {
        var container = new HtmlContainer(this) { AvoidAsyncImagesLoading = true, AvoidImagesLateLoading = true, IsContextMenuEnabled = false };
        container.ImageLoad += (_, e) => LoadImage(e, page);
        // A non-empty stylesheet stops the renderer's own synchronous download; the page's <style> blocks still apply.
        container.StylesheetLoad += (_, e) => e.SetStyleSheet = " ";
        container.LinkClicked += (_, e) => OpenLink(e, page);
        container.ScrollChange += (_, e) => Dispatcher.UIThread.Post(() => ScrollTo(e.X, e.Y));
        container.Refresh += (_, _) => Dispatcher.UIThread.Post(InvalidateVisual); // selection changes
        container.SetHtml(html);
        container.MaxSize = new Size(width, 0);
        container.PerformLayout();
        return container;
    }

    void Show(HtmlContainer? container, double width)
    {
        var old = _shown;
        (_shown, _laidOutWidth) = (container, width);
        old?.Dispose();
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => _shown?.ActualSize ?? default;

    public override void Render(DrawingContext context)
    {
        if (_shown is not { } page || _viewport.Width <= 0 || _viewport.Height <= 0) return;
        // Paint only the visible part: the renderer culls boxes outside (0, 0, MaxSize) after shifting them by ScrollOffset, so the
        // viewport is shifted to the origin and the drawing shifted back.
        page.ScrollOffset = new Point(-_viewport.X, -_viewport.Y);
        page.MaxSize = new Size(_viewport.Width, _viewport.Height);
        using (context.PushTransform(Matrix.CreateTranslation(_viewport.X, _viewport.Y)))
            page.PerformPaint(context, new Rect(_viewport.Size));
        page.ScrollOffset = default; // pointer hit tests use page coordinates
        page.MaxSize = new Size(_laidOutWidth, 0);
    }

    void ScrollTo(double x, double y)
    {
        if (this.FindAncestorOfType<ScrollViewer>() is { } scroller) scroller.Offset = new Vector(x, y);
    }

    // ---- Images and links ----

    Uri? Resolve(string src, Page page) =>
        Uri.TryCreate(src, UriKind.Absolute, out var abs) ? abs
        : page.BaseUrl is { } root && Uri.TryCreate(root, src, out var rel) ? rel
        : null;

    /// <summary>During a layout (pool thread): a downloaded image, or none for now and a download that lays the page out again.</summary>
    void LoadImage(HtmlImageLoadEventArgs e, Page page)
    {
        var src = e.Src?.Trim() ?? "";
        if (src.StartsWith("data:image", StringComparison.OrdinalIgnoreCase) && src.Length <= MaxInlineImage) return; // decoded by the renderer
        e.Handled = true;
        Bitmap? image = null;
        if (Resolve(src, page) is { Scheme: "http" or "https" } uri)
        {
            var start = false;
            lock (page.Images)
            {
                if (!page.Images.TryGetValue(uri.AbsoluteUri, out image) && page.Images.Count < MaxImages)
                {
                    page.Images[uri.AbsoluteUri] = null; // pending
                    start = true;
                }
            }
            if (start) _ = DownloadAsync(uri, page);
        }
        if (image is null) e.Callback();
        else e.Callback(image);
    }

    async Task DownloadAsync(Uri uri, Page page)
    {
        var ct = page.Cancel.Token;
        Bitmap? bitmap = null;
        try
        {
            await Downloads.WaitAsync(ct);
            try
            {
                using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxImageBytes) return;
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await body.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + read > MaxImageBytes) return;
                    buffer.Write(chunk, 0, read);
                }
                buffer.Position = 0;
                bitmap = new Bitmap(buffer); // on the pool: the awaits above don't return to the UI thread (no context)
            }
            finally { Downloads.Release(); }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or ArgumentException
            or InvalidOperationException or NotSupportedException or FormatException)
        {
            return; // unreachable, too slow or not an image: none, as a browser shows a broken one
        }
        lock (page.Images) page.Images[uri.AbsoluteUri] = bitmap;
        Dispatcher.UIThread.Post(() => RelayoutForImages(page));
    }

    /// <summary>Images arriving together cause one layout.</summary>
    async void RelayoutForImages(Page page)
    {
        if (_relayoutQueued || page != _page) return;
        _relayoutQueued = true;
        await Task.Delay(250);
        _relayoutQueued = false;
        if (page == _page) ScheduleLayout();
    }

    void OpenLink(HtmlLinkClickedEventArgs e, Page page)
    {
        if (e.Link is null || e.Link.StartsWith('#')) return; // in-page anchors scroll
        e.Handled = true;
        if (Resolve(e.Link, page) is { Scheme: "http" or "https" or "mailto" } uri && TopLevel.GetTopLevel(this) is { } top)
            _ = top.Launcher.LaunchUriAsync(uri);
    }
}
