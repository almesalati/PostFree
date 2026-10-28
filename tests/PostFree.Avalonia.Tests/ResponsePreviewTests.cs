using System.Diagnostics;
using System.Text;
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
            await Settle(window, 4);
            Console.WriteLine($"PREVIEW {name,-10} {model.Kind,-6} {body.Length,9:N0} B  shown {ms,7:0} ms  worst UI stall {worst,4:0} ms  {model.PreviewMessage}");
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
