using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.Versioning;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PDFtoImage;
using SkiaSharp;

namespace PostFree.Desktop.Views;

/// <summary>
/// PDF viewer for the response Preview (PDFium through PDFtoImage). The page sizes are read off the UI thread when <see cref="Data"/>
/// is set; the page list is virtualized, and only pages that are scrolled into view are rendered, one batch at a time on the
/// thread pool, at the current zoom and screen scaling. Bitmaps of pages scrolled away are kept for the last few, then released.
/// </summary>
public partial class PdfView : UserControl
{
    const double PointsToDips = 96d / 72d, MinZoom = 0.25, MaxZoom = 4, Step = 1.25;
    /// <summary>Rendered pages kept after they scroll out of view.</summary>
    const int Cached = 6;

    public static readonly StyledProperty<byte[]?> DataProperty = AvaloniaProperty.Register<PdfView, byte[]?>(nameof(Data));
    /// <summary>"Open externally" in the toolbar.</summary>
    public static readonly StyledProperty<ICommand?> OpenCommandProperty = AvaloniaProperty.Register<PdfView, ICommand?>(nameof(OpenCommand));

    readonly ObservableCollection<PdfPage> _pages = [];
    readonly List<PdfPage> _pending = [], _hidden = [];
    double _zoom = 1;
    bool _fitWidth = true, _rendering;
    /// <summary>Bumped on every new document: renders of an older one are dropped.</summary>
    int _generation;

    /// <summary>PDFium ships for the desktop platforms the app runs on.</summary>
    [SupportedOSPlatformGuard("windows"), SupportedOSPlatformGuard("linux"), SupportedOSPlatformGuard("macos")]
    static bool Supported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public PdfView()
    {
        InitializeComponent();
        Pages.ItemsSource = _pages;
        Pages.ContainerPrepared += (_, e) => Show(e.Container.DataContext as PdfPage, true);
        Pages.ContainerClearing += (_, e) => Show(e.Container.DataContext as PdfPage, false);
        Scroller.SizeChanged += (_, e) =>
        {
            if (_fitWidth && e.WidthChanged) ApplyZoom(FitZoom());
        };
    }

    public byte[]? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public ICommand? OpenCommand
    {
        get => GetValue(OpenCommandProperty);
        set => SetValue(OpenCommandProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataProperty) _ = LoadAsync(Data);
        else if (change.Property == OpenCommandProperty) OpenButton.Command = OpenCommand;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Clear();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_pages.Count == 0 && Data is { } data) _ = LoadAsync(data);
    }

    void Clear()
    {
        _generation++;
        _pending.Clear();
        _hidden.Clear();
        foreach (var page in _pages) page.Release();
        _pages.Clear();
    }

    async Task LoadAsync(byte[]? pdf)
    {
        Clear();
        if (pdf is null) return;
        var generation = _generation;
        Status.Text = "Opening…";
        var t = Perf.Now;
        try
        {
            var sizes = await Task.Run(() => Supported ? Conversion.GetPageSizes(pdf) : throw new PlatformNotSupportedException());
            if (generation != _generation) return;
            foreach (var (size, i) in sizes.Select((s, i) => (s, i))) _pages.Add(new PdfPage(i, size.Width * PointsToDips, size.Height * PointsToDips));
            Status.Text = _pages.Count == 1 ? "1 page" : $"{_pages.Count} pages";
            ApplyZoom(_fitWidth ? FitZoom() : _zoom);
            Perf.Log($"pdf opened ({_pages.Count} pages)", t);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // PDFium reports broken, encrypted and unsupported files as exceptions of its wrapper's own types.
            if (generation == _generation) Status.Text = "Can't open this PDF: " + ex.Message;
        }
    }

    // ---- Zoom ----

    double FitZoom()
    {
        var widest = _pages.Count == 0 ? 0 : _pages.Max(p => p.PageWidth);
        var room = Scroller.Bounds.Width - Pages.Margin.Left - Pages.Margin.Right - 20; // the vertical scrollbar
        return widest > 0 && room > 0 ? room / widest : 1;
    }

    void ApplyZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        ZoomText.Text = (_zoom * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
        foreach (var page in _pages) page.SetZoom(_zoom);
        foreach (var page in _pages.Where(p => p.IsShown)) Request(page);
    }

    void ZoomIn_Click(object? sender, RoutedEventArgs e) => SetZoom(_zoom * Step);
    void ZoomOut_Click(object? sender, RoutedEventArgs e) => SetZoom(_zoom / Step);
    void ActualSize_Click(object? sender, RoutedEventArgs e) => SetZoom(1);

    void FitWidth_Click(object? sender, RoutedEventArgs e)
    {
        _fitWidth = true;
        ApplyZoom(FitZoom());
    }

    void SetZoom(double zoom)
    {
        _fitWidth = false;
        ApplyZoom(zoom);
    }

    // ---- Rendering ----

    void Show(PdfPage? page, bool shown)
    {
        if (page is null) return;
        page.IsShown = shown;
        if (shown)
        {
            _hidden.Remove(page);
            Request(page);
            return;
        }
        _pending.Remove(page);
        if (page.Image is null) return;
        _hidden.Add(page);
        if (_hidden.Count > Cached)
        {
            _hidden[0].Release();
            _hidden.RemoveAt(0);
        }
    }

    /// <summary>Resolution pages are rendered at: the current zoom times the screen scaling (96 DPI at 100 % on a 1x screen).</summary>
    int TargetDpi => (int)Math.Round(96 * _zoom * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1));

    void Request(PdfPage page)
    {
        if (page.RenderedDpi == TargetDpi || _pending.Contains(page)) return;
        _pending.Add(page);
        if (!_rendering) _ = RenderAsync();
    }

    /// <summary>
    /// Renders the pending pages in batches (one document load per batch) until none are left; each page is applied as it comes.
    /// A page that scrolled away or a zoom change meanwhile only costs the rest of that batch.
    /// </summary>
    async Task RenderAsync()
    {
        _rendering = true;
        try
        {
            while (_pending.Count > 0 && Data is { } pdf)
            {
                var generation = _generation;
                var dpi = TargetDpi;
                var batch = _pending.ToList();
                _pending.Clear();
                var t = Perf.Now;
                await Task.Run(() =>
                {
                    try
                    {
                        if (!Supported) return;
                        var options = new RenderOptions(Dpi: dpi, WithAnnotations: true);
                        var i = 0;
                        foreach (var image in Conversion.ToImages(pdf, batch.Select(p => p.Index), options: options))
                        {
                            var page = batch[i++];
                            var bitmap = ToBitmap(image);
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (generation != _generation || !page.IsShown && !_hidden.Contains(page)) bitmap.Dispose();
                                else page.SetImage(bitmap, dpi);
                            });
                            if (Volatile.Read(ref _generation) != generation) break;
                        }
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // A page PDFium can't draw stays blank; the others still render.
                    }
                });
                Perf.Log($"pdf rendered {batch.Count} page(s) at {dpi} dpi", t);
            }
        }
        finally { _rendering = false; }
    }

    /// <summary>Copies a rendered page into an Avalonia bitmap (any thread) and frees the Skia one.</summary>
    static Bitmap ToBitmap(SKBitmap page)
    {
        using (page)
        {
            var format = page.ColorType == SKColorType.Rgba8888 ? PixelFormat.Rgba8888 : PixelFormat.Bgra8888;
            return new Bitmap(format, AlphaFormat.Premul, page.GetPixels(), new PixelSize(page.Width, page.Height), new Vector(96, 96), page.RowBytes);
        }
    }
}

/// <summary>One PDF page: its size in DIPs at the current zoom and, once rendered, its bitmap.</summary>
public sealed partial class PdfPage(int index, double pageWidth, double pageHeight) : ObservableObject
{
    public int Index => index;
    /// <summary>Size at 100 % in DIPs.</summary>
    public double PageWidth { get; } = pageWidth;
    public double PageHeight { get; } = pageHeight;
    [ObservableProperty] public partial double Width { get; private set; } = pageWidth;
    [ObservableProperty] public partial double Height { get; private set; } = pageHeight;
    [ObservableProperty] public partial Bitmap? Image { get; private set; }
    internal bool IsShown { get; set; }
    internal int RenderedDpi { get; private set; }

    internal void SetZoom(double zoom) => (Width, Height) = (PageWidth * zoom, PageHeight * zoom);

    internal void SetImage(Bitmap? image, int dpi)
    {
        var old = Image;
        Image = image;
        RenderedDpi = dpi;
        old?.Dispose();
    }

    internal void Release() => SetImage(null, 0);
}
