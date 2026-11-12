using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;
using TheArtOfDev.HtmlRenderer.Avalonia;
using TheArtOfDev.HtmlRenderer.Core.Entities;

namespace PostFree.Desktop.Views;

/// <summary>
/// HTML preview of a response, drawn by the managed HTML/CSS renderer, which runs no script. Put it in a ScrollViewer.
/// The page is parsed and laid out on the thread pool into a new renderer container, which then replaces the shown one on the UI
/// thread (keeping the scroll position); painting covers only the visible part. Network access is images and stylesheets only:
/// http(s) URLs, relative ones resolved against <see cref="BaseUrl"/> (the request URL), are downloaded off the UI thread with size,
/// count and time caps, without the workspace's cookies or auth, and the page is laid out again once they arrive. file: URLs are
/// never loaded; links open in the browser. <see cref="Zoom"/> lays the page out at width / zoom and paints it scaled
/// (Ctrl+wheel, Ctrl+= / Ctrl+- / Ctrl+0); the layout for a new zoom waits until zooming pauses. Before parsing, the page's CSS is
/// rewritten into what the renderer reads (HtmlPreview.Css.cs: custom properties, rem, flex and grid, shorthands).
/// </summary>
public sealed partial class HtmlPreview : Control
{
    const int MaxImageBytes = 5 * 1024 * 1024, MaxImages = 64, MaxInlineImage = 512 * 1024;
    const int MaxStylesheetBytes = 1024 * 1024, MaxStylesheets = 16;
    const double WheelStep = 1.1;

    // NOTE: its own client, so a page's images and stylesheets never carry the workspace's cookies, auth or proxy settings.
    static readonly HttpClient Http = new(new SocketsHttpHandler { UseCookies = false, AutomaticDecompression = System.Net.DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", PostFree.Core.Http.HttpEngine.DefaultUserAgent } },
    };
    static readonly SemaphoreSlim Downloads = new(4);

    public static readonly StyledProperty<string?> HtmlProperty = AvaloniaProperty.Register<HtmlPreview, string?>(nameof(Html));
    public static readonly StyledProperty<string?> BaseUrlProperty = AvaloniaProperty.Register<HtmlPreview, string?>(nameof(BaseUrl));
    public static readonly StyledProperty<double> ZoomProperty = AvaloniaProperty.Register<HtmlPreview, double>(nameof(Zoom), 1,
        defaultBindingMode: BindingMode.TwoWay,
        coerce: (_, z) => double.IsFinite(z) ? Math.Clamp(z, ResponseViewModel.MinZoom, ResponseViewModel.MaxZoom) : 1);

    /// <summary>The laid-out page being shown (UI thread only); layouts build a new one.</summary>
    HtmlContainer? _shown;
    /// <summary>Layout width of <see cref="_shown"/>, in page units (the control's width / zoom).</summary>
    double _laidOutWidth;
    /// <summary>Visible part of this control, in its own (zoomed) units.</summary>
    Rect _viewport;
    bool _layoutRunning, _layoutAgain, _relayoutQueued;
    /// <summary>Where the next zoom step keeps its point still, relative to the viewport (Ctrl+wheel: the pointer).</summary>
    Point _zoomAnchor;
    /// <summary>Per page (<see cref="Html"/> value); read by layouts on the pool.</summary>
    Page _page = new(null);
    /// <summary>The layout for a new zoom waits for a pause, so a burst of wheel steps costs one.</summary>
    readonly DispatcherTimer _zoomLayout = new() { Interval = TimeSpan.FromMilliseconds(150) };
    /// <summary>
    /// The renderer reads pointer positions with GetPosition(control): this empty child carries the zoom as a render transform, so
    /// positions relative to it are page units.
    /// </summary>
    readonly Control _pageUnits = new() { IsHitTestVisible = false, RenderTransformOrigin = RelativePoint.TopLeft };

    sealed class Page(Uri? baseUrl)
    {
        public readonly Uri? BaseUrl = baseUrl;
        public readonly CancellationTokenSource Cancel = new();
        /// <summary>Downloaded images by URL (null: pending or failed); lock it.</summary>
        // NOTE: the bitmaps are left to the GC with the page (a new page or response replaces it): the containers that may still
        // paint them are swapped asynchronously. At most MaxImages × MaxImageBytes per page.
        public readonly Dictionary<string, Bitmap?> Images = [];
        /// <summary>Downloaded stylesheets by URL (null: pending; "": failed); lock it.</summary>
        public readonly Dictionary<string, string?> Styles = [];
        /// <summary>Stylesheets fetched for @import rules, counted against <see cref="MaxStylesheets"/> with <see cref="Styles"/>.</summary>
        public int Imports;
    }

    static HtmlPreview() => FocusableProperty.OverrideDefaultValue<HtmlPreview>(true); // Ctrl+C / Ctrl+A on the selection, zoom keys

    public HtmlPreview()
    {
        VisualChildren.Add(_pageUnits);
        EffectiveViewportChanged += (_, e) =>
        {
            _viewport = e.EffectiveViewport;
            if (!_zoomLayout.IsEnabled && Math.Abs(_viewport.Width / Zoom - _laidOutWidth) > 1) ScheduleLayout();
            InvalidateVisual(); // paint the part scrolled into view
        };
        _zoomLayout.Tick += (_, _) =>
        {
            _zoomLayout.Stop();
            if (Math.Abs(_viewport.Width / Zoom - _laidOutWidth) > 1) ScheduleLayout(); // not when zoomed back to the laid-out zoom
        };
        PointerMoved += (_, e) => _shown?.HandleMouseMove(this, e.GetPosition(_pageUnits));
        PointerExited += (_, _) => _shown?.HandleMouseLeave(this);
        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) _shown?.HandleLeftMouseDown(_pageUnits, e);
        };
        PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left) _shown?.HandleLeftMouseUp(_pageUnits, e);
        };
        DoubleTapped += (_, e) => _shown?.HandleMouseDoubleClick(_pageUnits, e);
        KeyDown += (_, e) => _shown?.HandleKeyDown(this, e);
        PointerWheelChanged += (_, e) =>
        {
            if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0 || e.Delta.Y == 0) return;
            if (Scroller is { } scroller) _zoomAnchor = e.GetPosition(scroller);
            Zoom *= e.Delta.Y > 0 ? WheelStep : 1 / WheelStep;
            _zoomAnchor = default; // also at a limit, where the zoom didn't change
            e.Handled = true; // not a scroll
        };

        Shortcut(AppShortcuts.PreviewZoomIn, () => Zoom *= ResponseViewModel.ZoomStep);
        Shortcut(AppShortcuts.PreviewZoomOut, () => Zoom /= ResponseViewModel.ZoomStep);
        Shortcut(AppShortcuts.PreviewZoomReset, () => Zoom = 1);

        var copy = new MenuItem { Header = "Copy", InputGesture = new KeyGesture(Key.C, KeyModifiers.Control), Command = new RelayCommand(Copy) };
        ContextMenu = new ContextMenu
        {
            Items =
            {
                copy,
                new Separator(),
                new MenuItem { Header = "Reload images and styles", Command = new RelayCommand(Reload) },
                new MenuItem { Header = "Reset zoom", Command = new RelayCommand(() => Zoom = 1), InputGesture = ShortcutKeys.Gesture(AppShortcuts.PreviewZoomReset) },
            },
        };
        ContextMenu.Opening += (_, _) => copy.IsEnabled = !string.IsNullOrEmpty(_shown?.SelectedText);
    }

    void Shortcut(Shortcut shortcut, Action action)
    {
        var binding = new KeyBinding { Command = new RelayCommand(action) };
        ShortcutKeys.Bind(binding, shortcut);
        KeyBindings.Add(binding);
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

    /// <summary>1 = 100%; between <see cref="ResponseViewModel.MinZoom"/> and <see cref="ResponseViewModel.MaxZoom"/>.</summary>
    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    ScrollViewer? Scroller => this.FindAncestorOfType<ScrollViewer>();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ZoomProperty) OnZoomChanged(change.GetOldValue<double>(), change.GetNewValue<double>());
        else if (change.Property == HtmlProperty || change.Property == BaseUrlProperty)
        {
            _page.Cancel.Cancel(); // its downloads; its bitmaps go with the container that shows them
            _page = new(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var root) ? root : null);
            Show(null, 0); // not the previous page while the new one is laid out
            if (Scroller is { } scroller) scroller.Offset = default; // a new page starts at the top
            ScheduleLayout();
        }
    }

    /// <summary>Repaints the shown layout at the new zoom at once (keeping the anchor point still); the layout for it follows later.</summary>
    void OnZoomChanged(double old, double zoom)
    {
        _pageUnits.RenderTransform = new ScaleTransform(zoom, zoom);
        var anchor = _zoomAnchor;
        _zoomAnchor = default;
        if (_shown is not null && Scroller is { } scroller)
        {
            var offset = (scroller.Offset + anchor) * (zoom / old) - anchor;
            InvalidateMeasure();
            InvalidateVisual();
            KeepScroll(scroller, offset);
        }
        _zoomLayout.Stop();
        _zoomLayout.Start();
    }

    /// <summary>Drops the page's downloaded images and styles and fetches them again (failed or changed ones).</summary>
    void Reload()
    {
        _page.Cancel.Cancel();
        _page = new(_page.BaseUrl);
        ScheduleLayout();
    }

    void Copy()
    {
        if (_shown?.SelectedText is { Length: > 0 } text) ResponseViewModel.Copy(text);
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
                var (html, width, page) = (Html, _viewport.Width / Zoom, _page);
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

    /// <summary>Parses and lays out <paramref name="html"/> at <paramref name="width"/> (any thread): only images and styles already downloaded show.</summary>
    HtmlContainer Build(string html, double width, Page page)
    {
        var vars = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (page.Styles)
            foreach (var sheet in page.Styles.Values)
                if (sheet is { Length: > 0 }) CollectVariables(sheet, vars);
        html = PrepareHtml(html, vars);
        var container = new HtmlContainer(this) { AvoidAsyncImagesLoading = true, AvoidImagesLateLoading = true, IsContextMenuEnabled = false };
        container.ImageLoad += (_, e) => LoadImage(e, page);
        // A non-empty stylesheet stops the renderer's own synchronous download (also for ones not downloaded yet or failed).
        container.StylesheetLoad += (_, e) => e.SetStyleSheet = LoadStylesheet(e, page) is { Length: > 0 } css ? PrepareCss(css, vars) : " ";
        container.LinkClicked += (_, e) => OpenLink(e, page);
        container.ScrollChange += (_, e) => Dispatcher.UIThread.Post(() => ScrollTo(e.X, e.Y));
        container.Refresh += (_, _) => Dispatcher.UIThread.Post(InvalidateVisual); // selection changes
        container.SetHtml(html, BaseCss);
        container.MaxSize = new Size(width, 0);
        container.PerformLayout();
        return container;
    }

    /// <summary>Shows a new layout of the page, at the same scroll position (a new page reset it to the top before).</summary>
    void Show(HtmlContainer? container, double width)
    {
        var old = _shown;
        var scroller = container is null ? null : Scroller;
        var offset = scroller?.Offset ?? default;
        (_shown, _laidOutWidth) = (container, width);
        old?.Dispose();
        InvalidateMeasure();
        InvalidateVisual();
        if (scroller is not null) KeepScroll(scroller, offset);
    }

    /// <summary>Sets <paramref name="offset"/> once the new size is measured, so it isn't clamped to the old one.</summary>
    static void KeepScroll(ScrollViewer scroller, Vector offset)
    {
        scroller.UpdateLayout(); // cheap: the preview's measure is its laid-out size
        scroller.Offset = offset;
    }

    protected override Size MeasureOverride(Size availableSize) => _shown?.ActualSize * Zoom ?? default;

    protected override Size ArrangeOverride(Size finalSize)
    {
        _pageUnits.Arrange(default);
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        if (_shown is not { } page || _viewport.Width <= 0 || _viewport.Height <= 0) return;
        // Paint only the visible part: the renderer culls boxes outside (0, 0, MaxSize) after shifting them by ScrollOffset, so the
        // viewport (in page units) is shifted to the origin and the drawing shifted back and scaled.
        var zoom = Zoom;
        var visible = new Rect(_viewport.X / zoom, _viewport.Y / zoom, _viewport.Width / zoom, _viewport.Height / zoom);
        page.ScrollOffset = new Point(-visible.X, -visible.Y);
        page.MaxSize = visible.Size;
        using (context.PushTransform(Matrix.CreateTranslation(visible.X, visible.Y) * Matrix.CreateScale(zoom, zoom)))
            page.PerformPaint(context, new Rect(visible.Size));
        page.ScrollOffset = default; // pointer hit tests use page coordinates
        page.MaxSize = new Size(_laidOutWidth, 0);
    }

    /// <summary>In-page anchors: <paramref name="x"/>, <paramref name="y"/> in page units.</summary>
    void ScrollTo(double x, double y)
    {
        if (Scroller is { } scroller) scroller.Offset = new Vector(x, y) * Zoom;
    }

    // ---- Images, stylesheets and links ----

    static Uri? Resolve(string src, Uri? root) =>
        Uri.TryCreate(src, UriKind.Absolute, out var abs) ? abs
        : root is not null && Uri.TryCreate(root, src, out var rel) ? rel
        : null;

    /// <summary>During a layout (pool thread): a downloaded image, or none for now and a download that lays the page out again.</summary>
    void LoadImage(HtmlImageLoadEventArgs e, Page page)
    {
        var src = e.Src?.Trim() ?? "";
        if (src.StartsWith("data:image", StringComparison.OrdinalIgnoreCase) && src.Length <= MaxInlineImage) return; // decoded by the renderer
        e.Handled = true;
        Bitmap? image = null;
        if (Resolve(src, page.BaseUrl) is { Scheme: "http" or "https" } uri)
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
            if (start) _ = DownloadImageAsync(uri, page);
        }
        if (image is null) e.Callback();
        else e.Callback(image);
    }

    async Task DownloadImageAsync(Uri uri, Page page)
    {
        Bitmap? bitmap = null;
        if (await FetchAsync(uri, MaxImageBytes, page.Cancel.Token) is { } bytes)
            try { bitmap = new Bitmap(bytes); } // on the pool: the awaits don't return to the UI thread (no context)
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or FormatException or IOException) { }
        lock (page.Images) page.Images[uri.AbsoluteUri] = bitmap;
        Dispatcher.UIThread.Post(() => RelayoutSoon(page));
    }

    /// <summary>During a layout (pool thread): a &lt;link rel=stylesheet&gt;'s CSS if downloaded, else null and a download.</summary>
    string? LoadStylesheet(HtmlStylesheetLoadEventArgs e, Page page)
    {
        if (e.Attributes is { } attributes && attributes.TryGetValue("media", out var media) && IsPrintOnly(media)) return null;
        if (Resolve(e.Src?.Trim() ?? "", page.BaseUrl) is not { Scheme: "http" or "https" } uri) return null; // never file:
        lock (page.Styles)
        {
            if (page.Styles.TryGetValue(uri.AbsoluteUri, out var css)) return css;
            if (page.Styles.Count + page.Imports >= MaxStylesheets) return null;
            page.Styles[uri.AbsoluteUri] = null; // pending
        }
        _ = DownloadStylesheetAsync(uri, page);
        return null;
    }

    // NOTE: @import is followed one level (an imported sheet's own @import rules are dropped), within the same count and size caps;
    // its media list is only checked for print. The page's own <style> blocks' @import rules aren't followed (the renderer ignores them).
    async Task DownloadStylesheetAsync(Uri uri, Page page)
    {
        var css = await FetchCssAsync(uri, page);
        if (css is not null)
        {
            var imports = ImportRule().Matches(css);
            if (SafeCount(imports) > 0)
            {
                var sheets = await Task.WhenAll(imports.Select(m => ImportAsync(m, uri, page)));
                var sb = new StringBuilder(css.Length + sheets.Sum(s => s.Length));
                var at = 0;
                for (var i = 0; i < imports.Count; i++)
                {
                    sb.Append(css, at, imports[i].Index - at).Append(sheets[i]).Append('\n');
                    at = imports[i].Index + imports[i].Length;
                }
                css = sb.Append(css, at, css.Length - at).ToString();
            }
        }
        lock (page.Styles) page.Styles[uri.AbsoluteUri] = css ?? "";
        if (css is not null) Dispatcher.UIThread.Post(() => RelayoutSoon(page));
    }

    static async Task<string> ImportAsync(Match rule, Uri sheet, Page page)
    {
        if (IsPrintOnly(rule.Groups["media"].Value) || Resolve(rule.Groups["url"].Value.Trim(), sheet) is not { Scheme: "http" or "https" } uri) return "";
        lock (page.Styles)
        {
            if (page.Styles.Count + page.Imports >= MaxStylesheets) return "";
            page.Imports++;
        }
        if (await FetchCssAsync(uri, page) is not { } css) return "";
        try { return ImportRule().Replace(css, ""); }
        catch (RegexMatchTimeoutException) { return ""; }
    }

    /// <summary>A stylesheet's text with its url(…) references made absolute (they're relative to the sheet, not the page).</summary>
    static async Task<string?> FetchCssAsync(Uri uri, Page page)
    {
        if (await FetchAsync(uri, MaxStylesheetBytes, page.Cancel.Token) is not { } bytes) return null;
        var css = Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length).TrimStart('﻿');
        try
        {
            return CssUrl().Replace(css, m =>
                m.Groups["url"].Value.Trim() is var url && !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && Resolve(url, uri) is { } abs
                    ? $"url({m.Groups["q"].Value}{abs.AbsoluteUri}{m.Groups["q"].Value})"
                    : m.Value);
        }
        catch (RegexMatchTimeoutException)
        {
            return css; // a pathological sheet: its relative url(…)s stay unresolved
        }
    }

    /// <summary>The number of matches, or 0 when the scan timed out (then the sheet's @import rules are left as they are).</summary>
    static int SafeCount(MatchCollection matches)
    {
        try { return matches.Count; }
        catch (RegexMatchTimeoutException) { return 0; }
    }

    static bool IsPrintOnly(string media) =>
        media.Contains("print", StringComparison.OrdinalIgnoreCase) && !media.Contains("screen", StringComparison.OrdinalIgnoreCase)
        && !media.Contains("all", StringComparison.OrdinalIgnoreCase);

    /// <summary>The body of a successful http(s) GET of at most <paramref name="maxBytes"/>, or null (unreachable, too slow, too big).</summary>
    static async Task<MemoryStream?> FetchAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        try
        {
            await Downloads.WaitAsync(ct);
            try
            {
                using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes) return null;
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await body.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + read > maxBytes) return null;
                    buffer.Write(chunk, 0, read);
                }
                buffer.Position = 0;
                return buffer;
            }
            finally { Downloads.Release(); }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            return null; // as a browser shows a broken image or an unstyled page
        }
    }

    /// <summary>Images and stylesheets arriving together cause one layout.</summary>
    async void RelayoutSoon(Page page)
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
        if (Resolve(e.Link, page.BaseUrl) is { Scheme: "http" or "https" or "mailto" } uri && TopLevel.GetTopLevel(this) is { } top)
            _ = top.Launcher.LaunchUriAsync(uri);
    }

    // Bounded classes and a match timeout: a hostile 1 MB sheet of unclosed url( or @import can't keep a pool thread busy.
    [GeneratedRegex(@"url\(\s*(?<q>['""]?)(?<url>[^'"")]{0,4096})\k<q>\s*\)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex CssUrl();

    [GeneratedRegex(@"@import\s+(?:url\(\s*)?(?<q>['""]?)(?<url>[^'""\s);]{1,4096})\k<q>\s*\)?(?<media>[^;{}]{0,512});", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex ImportRule();
}
