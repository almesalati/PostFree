using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Response Preview: the view picked for a body kind, HTML without scripts, PDF pages rendered as they come into view.</summary>
[Collection(nameof(SmokeTests))] // the last picked body views are static
public sealed class ResponsePreviewTests
{
    static ResponseViewModel Response(string? contentType, byte[] body) =>
        new(new ResponseData(200, "OK", [], body, TimeSpan.FromMilliseconds(1), contentType) { RequestUrl = "https://example.com/docs/" }, null, [], []);

    static ResponseViewModel Response(string? contentType, string body) => Response(contentType, Encoding.UTF8.GetBytes(body));

    /// <summary>A valid PDF of <paramref name="pages"/> letter pages, each a filled square (no fonts).</summary>
    internal static byte[] Pdf(int pages)
    {
        List<string> objects = ["<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(" ", Enumerable.Range(0, pages).Select(i => $"{3 + 2 * i} 0 R"))}] /Count {pages} >>"];
        for (var i = 0; i < pages; i++)
        {
            const string content = "0 0.4 0.8 rg 72 520 200 200 re f";
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents {4 + 2 * i} 0 R >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) pdf.Append($"{o:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    [Fact]
    public void Images_and_pdfs_open_in_preview_other_bodies_keep_the_last_picked_view()
    {
        var json = Response("application/json", """{"a":1}""");
        json.BodyView = ResponseViewModel.RawView; // picked on a text body
        try
        {
            var pdf = Response("application/octet-stream", Pdf(1));
            Assert.Equal(BodyKind.Pdf, pdf.Kind);
            Assert.True(pdf.CanPreview);
            Assert.Equal(ResponseViewModel.PreviewView, pdf.BodyView);
            Assert.Equal(ResponseViewModel.RawView, Response("application/json", "[]").BodyView);

            pdf.BodyView = ResponseViewModel.RawView; // picked on a PDF: the next image or PDF opens there too
            Assert.Equal(ResponseViewModel.RawView, Response(null, Pdf(1)).BodyView);
            pdf.BodyView = ResponseViewModel.PreviewView;

            var html = Response("text/html", "<html><body>hi</body></html>");
            Assert.True(html.CanPreview);
            Assert.Equal(ResponseViewModel.RawView, html.BodyView); // HTML keeps the text default
            html.BodyView = ResponseViewModel.PreviewView;
            Assert.Equal(ResponseViewModel.PreviewView, Response("text/html", "<p>again</p>").BodyView);
            var text = Response("text/plain", "plain");
            Assert.False(text.CanPreview);
            Assert.Equal(ResponseViewModel.PrettyView, text.BodyView); // nothing to preview: Pretty
        }
        finally
        {
            json.BodyView = ResponseViewModel.PrettyView;
        }
    }

    [Fact]
    public async Task Html_preview_drops_scripts_and_frames()
    {
        var html = Response("text/html", "<html><head><script src=a.js></script><script>alert(1)</script></head>" +
            "<body><h1>Title</h1><iframe src=\"https://video.example\"></iframe><embed src=x.swf></body></html>");
        Assert.Null(html.PreviewHtml); // starts the build
        for (var i = 0; i < 100 && html.PreviewHtml is null; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal("<html><head></head><body><h1>Title</h1></body></html>", html.PreviewHtml);
        Assert.Equal("Open in browser", html.OpenExternalLabel);
        Assert.Contains("HTML page", html.KindDetails, StringComparison.Ordinal);
    }

    [Fact]
    public Task Pdf_pages_render_off_the_ui_thread() => Sta.Run(async () =>
    {
        var view = new PdfView { Data = Pdf(3) };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        window.Show();
        var pages = Array.Empty<PdfPage>();
        for (var i = 0; i < 200 && (pages.Length == 0 || pages[0].Image is null); i++)
        {
            await Sta.Idle(20);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            pages = [.. view.GetVisualDescendants().OfType<ItemsControl>().Single().Items.OfType<PdfPage>()];
        }
        Assert.Equal(3, pages.Length);
        Assert.NotNull(pages[0].Image);
        Assert.Equal(pages[0].Width / pages[0].PageWidth, pages[0].Height / (792 * 96d / 72), 3); // fit width keeps the aspect ratio
        window.Close();
    });

    /// <summary>
    /// A linked stylesheet is downloaded (its @import followed one level, not two) and the page laid out again; zoom repaints at
    /// once at the new scale with pointer positions in page units; a re-layout keeps the scroll position, a new page starts at the top.
    /// </summary>
    [Fact]
    public Task Html_preview_loads_stylesheets_zooms_and_keeps_the_scroll_position() => Sta.Run(async () =>
    {
        using var server = new CssServer(new()
        {
            ["/page.css"] = "@import \"more.css\";\nbody { margin: 0 }",
            ["/more.css"] = "@import url(deep.css);\n.box { height: 3000px }",
            ["/deep.css"] = ".deep { height: 50000px }",
        });
        var preview = new HtmlPreview
        {
            BaseUrl = server.Url + "index.html",
            Html = "<html><head><link rel=\"stylesheet\" href=\"page.css\"></head><body><div class=box>x</div><div class=deep>y</div></body></html>",
        };
        var scroller = new ScrollViewer { Content = preview };
        var window = new Window { Content = scroller, Width = 800, Height = 600 };
        window.Show();
        for (var i = 0; i < 200 && preview.DesiredSize.Height < 3000; i++) await Sta.Idle(20);
        var height = preview.DesiredSize.Height;
        Assert.InRange(height, 3000, 10000); // more.css applied, deep.css (a second-level @import) not
        Assert.DoesNotContain("/deep.css", server.Requests);

        preview.Zoom = 2;
        await Sta.Idle(); // before the debounced layout: the shown one, scaled
        Assert.Equal(height * 2, preview.DesiredSize.Height, 0);
        var child = preview.GetVisualChildren().OfType<Control>().Single();
        Assert.Equal(new Point(50, 60), preview.TranslatePoint(new Point(100, 120), child));

        scroller.Offset = new Vector(0, 1000);
        window.Width = 700; // a new layout at the new width
        for (var i = 0; i < 20; i++) await Sta.Idle(20);
        Assert.Equal(1000, scroller.Offset.Y);

        preview.Html = "<p>another page</p>";
        await Sta.Idle();
        Assert.Equal(0, scroller.Offset.Y);
        window.Close();
    });

    [Fact]
    public void Html_preview_rewrites_css_the_renderer_cannot_read()
    {
        Dictionary<string, string> vars = [];
        var html = HtmlPreview.PrepareHtml("""
            <style>:root { --accent: hsl(0, 100%, 50%); --gap: 1.5rem }
            body { display: flex; color: var(--accent); margin: var(--gap) } .row { display: inline-flex }
            .x { color: var(--missing, var(--accent)); border-color: var(--missing) }
            @font-face { font-family: Web; src: url("data:font/ttf;base64,AAAA1rem") }</style>
            <p style="background: rgba(0, 0, 0, .5) url('data:image/png;base64,iVBO;=') no-repeat !important; list-style: none">x</p>
            """, vars);
        Assert.Contains("body { display: block; color: rgb(255, 0, 0); margin: 24px }", html, StringComparison.Ordinal);
        Assert.Contains(".row { display: inline-block }", html, StringComparison.Ordinal);
        Assert.Contains(".x { color: rgb(255, 0, 0); border-color:  }", html, StringComparison.Ordinal); // undefined, no fallback: dropped
        Assert.DoesNotContain("@font-face", html, StringComparison.Ordinal);
        Assert.Contains("""style="background-color: rgba(0, 0, 0, 128) !important; background-image: url('data:image/png;base64,iVBO;=') !important; background-repeat: no-repeat !important; list-style-type: none">""", html, StringComparison.Ordinal);
        Assert.Equal("1.5rem", vars["--gap"]);
        Assert.Equal("rgb(107, 107, 107)", HtmlPreview.Color("hsl", "0 0% 42%"));
        Assert.Equal("rgba(0, 0, 0, 26)", HtmlPreview.Color("rgb", "0 0 0 / 10%"));
        Assert.Null(HtmlPreview.Color("rgb", "var(--r), 0, 0"));

        // Linear on a large page: a 1 MB inline font and image don't make the rewrite slow (no backtracking over them).
        var large = $"<style>body {{ background: url(\"data:image/png;base64,{new string('A', 300_000)}\") }} @font-face {{ src: url(\"data:font/ttf;base64,{new string('B', 700_000)}\") }}</style>";
        var t = Stopwatch.GetTimestamp();
        Assert.DoesNotContain("@font-face", HtmlPreview.PrepareHtml(large, []), StringComparison.Ordinal);
        Assert.InRange(Stopwatch.GetElapsedTime(t).TotalMilliseconds, 0, 3000); // ~30 ms; generous for a loaded machine
    }

    /// <summary>
    /// A page in today's CSS (custom properties, rem, a flex body, HTML5 sections, the background shorthand with a large inline
    /// image, an inline web font) used to show blank (the renderer gives a flex box no height); it's laid out with its colors and sizes.
    /// </summary>
    [Fact]
    public Task Html_preview_lays_out_a_page_in_modern_css() => Sta.Run(async () =>
    {
        var image = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(256, 256), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);
        using (var pixels = image.Lock())
        {
            var noise = new byte[256 * 256 * 4];
            new Random(1).NextBytes(noise); // incompressible: a ~250 KB PNG
            System.Runtime.InteropServices.Marshal.Copy(noise, 0, pixels.Address, noise.Length);
        }
        using var png = new MemoryStream();
        image.Save(png, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        var preview = new HtmlPreview
        {
            Html = $$"""
                <!DOCTYPE html><html><style>
                :root { --page: #336699; --card: var(--missing, #ffffff) }
                html, body { height: 100% }
                body { margin: 0; display: flex; flex-direction: column; background: var(--page) url("data:image/png;base64,{{Convert.ToBase64String(png.ToArray())}}") no-repeat }
                main { display: flex; flex-direction: column }
                .card { background-color: var(--card); padding: 2rem; width: 20rem }
                @font-face { font-family: Web; src: url("data:font/ttf;base64,{{new string('A', 400_000)}}") }
                </style><body><main><section class=card><h1>Title</h1><p>Text</p></section></main><div style="height: 10rem"></div></body></html>
                """,
        };
        var window = new Window { Content = new ScrollViewer { Content = preview }, Width = 800, Height = 600 };
        window.Show();
        for (var i = 0; i < 400 && preview.DesiredSize.Height <= 0; i++) await Sta.Idle(25);
        Assert.InRange(preview.DesiredSize.Height, 250, 600); // was 0: nothing shown
        for (var i = 0; i < 4; i++) { await Sta.Idle(20); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        Assert.Equal("#ffffff", Pixel(window, new Point(100, 8))); // the card, over the page's image
        Assert.Equal("#ffffff", Pixel(window, new Point(310, 8))); // 20rem wide (the renderer counts the padding in)
        Assert.Equal("#336699", Pixel(window, new Point(400, 8))); // the page's background color beside it
        Assert.Equal("#336699", Pixel(window, new Point(600, preview.DesiredSize.Height - 20)));
        window.Close();
    });

    /// <summary>A pixel of what the window shows now, as #rrggbb (the headless frame is RGBA).</summary>
    static string Pixel(TopLevel window, Point at)
    {
        using var frame = window.CaptureRenderedFrame()!;
        var pixel = new byte[4];
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
        try
        {
            frame.CopyPixels(new PixelRect((int)at.X, (int)at.Y, 1, 1), buffer, 4, 4);
            System.Runtime.InteropServices.Marshal.Copy(buffer, pixel, 0, 4);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
        return $"#{pixel[0]:x2}{pixel[1]:x2}{pixel[2]:x2}";
    }

    /// <summary>A minimal HTTP/1.1 server on loopback serving CSS by path (404 otherwise), recording the paths asked for.</summary>
    sealed class CssServer : IDisposable
    {
        readonly TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        public readonly System.Collections.Concurrent.ConcurrentBag<string> Requests = [];
        public string Url => $"http://127.0.0.1:{((System.Net.IPEndPoint)_listener.LocalEndpoint).Port}/";

        public CssServer(Dictionary<string, string> files)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream);
                    var path = (await reader.ReadLineAsync())?.Split(' ')[1] ?? "/";
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                    Requests.Add(path);
                    var body = Encoding.UTF8.GetBytes(files.GetValueOrDefault(path, ""));
                    var status = files.ContainsKey(path) ? "200 OK" : "404 Not Found";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/css\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                    await stream.WriteAsync(body);
                }
            });
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }

    [Fact]
    public void Preview_zoom_steps_within_limits_and_carries_to_the_next_response()
    {
        var html = Response("text/html", "<p>hi</p>");
        try
        {
            Assert.Equal("100%", html.ZoomText);
            html.ZoomInCommand.Execute(null);
            Assert.Equal("125%", html.ZoomText);
            Assert.Equal(1.25, Response("text/html", "<p>next</p>").PreviewZoom); // the last zoom picked
            for (var i = 0; i < 20; i++) html.ZoomOutCommand.Execute(null);
            Assert.Equal(ResponseViewModel.MinZoom, html.PreviewZoom);
        }
        finally
        {
            html.ZoomResetCommand.Execute(null);
        }
        Assert.Equal(1, html.PreviewZoom);
    }

    /// <summary>
    /// The real response pane with live responses (example.com, a public PDF), as PNGs in %TEMP%/postfree-preview, with the
    /// time to show each and the worst UI-thread stall. Run on demand:
    /// dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*ResponsePreviewTests" -- --explicit only
    /// </summary>
    [Fact(Explicit = true)]
    public Task Capture_live_previews() => Sta.Run(async () =>
    {
        var output = Path.Combine(Path.GetTempPath(), "postfree-preview");
        Directory.CreateDirectory(output);
        var root = Path.Combine(Path.GetTempPath(), "pf-preview-" + Guid.NewGuid().ToString("N"));
        var ws0 = WorkspaceStore.Create(root, "Preview");
        var store = new WorkspaceStore(root);
        var request = store.CreateRequest(store.CreateCollection(ws0, "Docs"), "Page");
        store.Save(request);

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(vm, settings) { Width = 1400, Height = 900 };
        window.Show();
        await vm.OpenRecentCommand.ExecuteAsync(root);
        var ws = vm.Workspace!;
        ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
        await Settle(window, 12);
        var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
        var worst = 0d;
        Perf.StartWatchdog(Dispatcher.UIThread, ms => worst = Math.Max(worst, ms), thresholdMs: 30, intervalMs: 10);

        using var http = new HttpClient { DefaultRequestHeaders = { { "User-Agent", "PostFree-tests/1.0" } } };
        foreach (var (name, url) in new[]
        {
            ("html", "https://example.com/"),
            ("pdf", "https://www.w3.org/WAI/ER/tests/xhtml/testfiles/resources/pdf/dummy.pdf"),
            ("pdf-large", "https://www.ecma-international.org/wp-content/uploads/ECMA-262_15th_edition_june_2024.pdf"),
            ("html-wiki", "https://en.wikipedia.org/wiki/HTTP"),
            ("html-rfc", "https://www.rfc-editor.org/rfc/rfc9110.html"),
            ("image", "https://www.w3.org/Graphics/PNG/nurbcup2si.png"),
        })
        {
            HttpResponseMessage response;
            byte[] body;
            try
            {
                response = await http.GetAsync(url);
                body = await response.Content.ReadAsByteArrayAsync();
            }
            catch (HttpRequestException ex)
            {
                Console.WriteLine($"PREVIEW {name,-10} skipped: {ex.Message}");
                continue;
            }
            var data = new ResponseData((int)response.StatusCode, "OK", [], body, TimeSpan.FromMilliseconds(1),
                response.Content.Headers.ContentType?.ToString()) { RequestUrl = url };
            var ui = Thread.CurrentThread;
            var model = await Task.Run(() => new ResponseViewModel(data, null, [], [], ui));
            if (model.Kind == BodyKind.Html) model.BodyView = ResponseViewModel.PreviewView;
            worst = 0;
            var t = Stopwatch.GetTimestamp();
            tab.Response = model;
            await Settle(window, 4);
            // Shown: an HTML page once laid out (on the pool), a PDF once its first page is drawn.
            for (var i = 0; i < 200 && !Shown(window, model.Kind); i++) await Settle(window, 1);
            var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            await Settle(window, 80); // images and stylesheets arrive and the page is laid out again
            var zoomStall = 0d;
            if (model.Kind == BodyKind.Html)
            {
                (zoomStall, worst) = (worst, 0);
                foreach (var zoom in new[] { 1.1, 1.21, 1.331, 1 }) // a Ctrl+wheel burst, then back
                {
                    model.PreviewZoom = zoom;
                    await Settle(window, 2);
                }
                await Settle(window, 40);
                (zoomStall, worst) = (worst, Math.Max(worst, zoomStall));
            }
            Console.WriteLine($"PREVIEW {name,-10} {model.Kind,-6} {body.Length,9:N0} B  shown {ms,7:0} ms  worst UI stall {worst,4:0} ms  zooming {zoomStall,4:0} ms  {model.PreviewMessage}");
            using var frame = window.CaptureRenderedFrame()!;
            frame.Save(Path.Combine(output, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            response.Dispose();
        }
        await ws.FlushOnExit();
        window.Close();
    });

    static bool Shown(Window window, BodyKind kind) => kind switch
    {
        BodyKind.Html => window.GetVisualDescendants().OfType<HtmlPreview>().Any(h => h.DesiredSize.Height > 0),
        BodyKind.Pdf => window.GetVisualDescendants().OfType<Image>().Any(i => i.Source is not null && i.DataContext is PdfPage),
        _ => true,
    };

    static async Task Settle(Window window, int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(25);
        }
    }
}
