using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICSharpCode.AvalonEdit.Document;
using PostFree.Core.Http;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// One run result, replaced wholesale on each send. Built off the UI thread: pretty-printing and the editor documents are made
/// there and handed to <c>owner</c> (the UI thread). Bodies over <see cref="LargeBody"/> are shown raw, unhighlighted, until "Format anyway".
/// The instance on the tab is the latest response; a past one picked from the history is shown through <see cref="Shown"/>
/// (ResponseViewModel.History.cs). JSON filter: ResponseViewModel.Filter.cs; tree and preview: ResponseViewModel.Tree.cs.
/// </summary>
public sealed partial class ResponseViewModel : ObservableObject
{
    public const int LargeBody = 2 * 1024 * 1024;

    /// <summary>Response sections (outer tabs) and body views (inner tabs), as tab indexes.</summary>
    public const int BodySection = 0, HeadersSection = 1, CookiesSection = 2, TestsSection = 3, ConsoleSection = 4, HistorySection = 5;
    public const int PrettyView = 0, RawView = 1, TreeView = 2, PreviewView = 3;

    /// <summary>The body view last picked by the user: the next response opens in it too.</summary>
    static int _lastBodyView;

    readonly Thread? _owner;
    readonly string _raw = "";

    public ResponseViewModel(RunResult result, Thread? owner = null) : this(result.Response, result.Error, result.Tests, result.Console, owner) { }

    public ResponseViewModel(ResponseData? data, string? error, IReadOnlyList<TestResult> tests, IReadOnlyList<string> console, Thread? owner = null)
    {
        _owner = owner;
        Data = data;
        Error = error;
        Tests = tests;
        ConsoleLines = [.. console.Select(ConsoleLine.From)];
        BodyView = _lastBodyView;
        TestsHeader = tests.Count == 0 ? "Tests" : $"Tests {tests.Count(t => t.Passed)}/{tests.Count}";
        FilteredTests = tests;
        if (data is null) return;

        StatusCode = data.StatusCode;
        StatusText = data.StatusCode == 0 ? "Error" : $"{data.StatusCode} {data.ReasonPhrase}".Trim();
        Time = Ms(data.Elapsed);
        TimeDetails = data.TimeToFirstByte is { } ttfb
            ? $"Time to first byte  {Ms(ttfb)}\nDownload  {Ms(data.Elapsed - ttfb)}\nTotal  {Ms(data.Elapsed)}"
            : $"Total  {Ms(data.Elapsed)}";
        long headerBytes = data.Headers.Sum(h => h.Key.Length + h.Value.Length + 4);
        Size = FormatSize(data.Body.Length + headerBytes);
        SizeDetails = $"Body  {FormatSize(data.Body.Length)}\nHeaders  {FormatSize(headerBytes)}";
        Headers = data.Headers;
        Cookies = [.. data.Headers.Where(h => h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)).Select(h => ResponseCookie.Parse(h.Value))];
        _raw = data.BodyText;
        RawDocument = Document(_raw, owner);
        IsLarge = data.Body.Length > LargeBody;
        var ct = data.ContentType ?? "";
        var json = IsLarge ? null : RequestTabViewModel.PrettyJson(_raw);
        IsJson = json is not null || IsLarge && _raw.AsSpan().TrimStart() is ['{' or '[', ..];
        IsImage = ct.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && !ct.Contains("svg", StringComparison.OrdinalIgnoreCase);
        (PrettyDocument, Language) = json is not null ? (Document(json, owner), "Json")
            : IsLarge ? (RawDocument, "")
            : ct.Contains("html", StringComparison.OrdinalIgnoreCase) ? (RawDocument, "HTML")
            : ct.Contains("xml", StringComparison.OrdinalIgnoreCase) ? (RawDocument, "XML")
            : (RawDocument, "");
        IsHtml = Language == "HTML";
    }

    public static ResponseViewModel FromError(string error) => new(null, error, [], []);

    /// <summary>A document owned by the UI thread (AvalonEdit checks thread access), even when built on the pool.</summary>
    static TextDocument Document(string text, Thread? owner)
    {
        var doc = new TextDocument(DisplayLines(text)) { UndoStack = { SizeLimit = 0 } };
        if (owner is not null && owner != Thread.CurrentThread) doc.SetOwnerThread(owner);
        return doc;
    }

    public ResponseData? Data { get; }
    public string? Error { get; }
    public int StatusCode { get; }
    public string StatusText { get; } = "Error";
    /// <summary>Success / Attention / Caution / Critical: picks the status pill color (theme brushes, so it follows a theme switch).</summary>
    public string StatusClass => StatusCode switch
    {
        >= 200 and < 300 => "Success",
        >= 300 and < 400 => "Attention",
        >= 400 and < 500 => "Caution",
        _ => "Critical",
    };
    public string Time { get; } = "";
    public string TimeDetails { get; } = "";
    /// <summary>Body plus headers.</summary>
    public string Size { get; } = "";
    public string SizeDetails { get; } = "";
    public TextDocument? RawDocument { get; }
    [ObservableProperty] public partial TextDocument? PrettyDocument { get; private set; }
    /// <summary>AvalonEdit highlighting name for <see cref="PrettyDocument"/>.</summary>
    [ObservableProperty] public partial string Language { get; private set; } = "";
    /// <summary>Over <see cref="LargeBody"/>: shown raw until <see cref="FormatAnywayCommand"/>.</summary>
    [ObservableProperty] public partial bool IsLarge { get; private set; }
    public bool IsJson { get; }
    public bool IsImage { get; }
    public bool IsHtml { get; }
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = [];
    public IReadOnlyList<ResponseCookie> Cookies { get; } = [];
    public string HeadersHeader => Headers.Count == 0 ? "Headers" : $"Headers {Headers.Count}";
    public string CookiesHeader => Cookies.Count == 0 ? "Cookies" : $"Cookies {Cookies.Count}";
    /// <summary>Body text as received (no display line breaks).</summary>
    public string BodyText => _raw;

    /// <summary>Outer tab: Body / Headers / Cookies / Tests / Console / History.</summary>
    [ObservableProperty] public partial int Section { get; set; }
    /// <summary>Body tab: Pretty / Raw / Tree / Preview.</summary>
    [ObservableProperty] public partial int BodyView { get; set; }
    partial void OnBodyViewChanged(int value) => _lastBodyView = value;

    // ---- Headers ----

    [ObservableProperty] public partial string HeaderFilter { get; set; } = "";
    public IReadOnlyList<KeyValuePair<string, string>> FilteredHeaders => HeaderFilter.Length == 0 ? Shown.Headers
        : [.. Shown.Headers.Where(h => h.Key.Contains(HeaderFilter, StringComparison.OrdinalIgnoreCase) || h.Value.Contains(HeaderFilter, StringComparison.OrdinalIgnoreCase))];
    partial void OnHeaderFilterChanged(string value) => OnPropertyChanged(nameof(FilteredHeaders));

    [RelayCommand] void CopyHeaders() => Copy(string.Join("\n", FilteredHeaders.Select(h => $"{h.Key}: {h.Value}")));

    // ---- Tests ----

    public IReadOnlyList<TestResult> Tests { get; }
    public string TestsHeader { get; }
    /// <summary>0 = all, 1 = passed, 2 = failed.</summary>
    [ObservableProperty] public partial int TestFilter { get; set; }
    [ObservableProperty] public partial IReadOnlyList<TestResult> FilteredTests { get; private set; }
    partial void OnTestFilterChanged(int value) =>
        FilteredTests = value switch { 1 => [.. Tests.Where(t => t.Passed)], 2 => [.. Tests.Where(t => !t.Passed)], _ => Tests };

    // ---- Console ----

    public ObservableCollection<ConsoleLine> ConsoleLines { get; }
    /// <summary>What the session keeps: the lines still shown (Clear empties it).</summary>
    public IReadOnlyList<string> Console => [.. ConsoleLines.Select(l => l.Text)];
    [RelayCommand] void ClearConsole() => ConsoleLines.Clear();
    [RelayCommand] void CopyConsole() => Copy(string.Join("\n", ConsoleLines.Select(l => l.Text)));

    // ---- Body actions (act on the shown response) ----

    [RelayCommand] void CopyBody() => Copy(Shown._raw);

    [RelayCommand]
    async Task SaveBody()
    {
        if (Shown.Data is not { } data) return;
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = "Save response", FileName = "response" + Extension(data.ContentType), Filter = "All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        try { await File.WriteAllBytesAsync(dlg.FileName, data.Body); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Views.Dialogs.ErrorAsync(ex.Message); }
    }

    [RelayCommand]
    async Task OpenExternal()
    {
        if (Shown.Data is not { } data) return;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "PostFree");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"response-{DateTime.Now:yyyyMMdd-HHmmss}{Extension(data.ContentType)}");
            var text = Shown.Language == "Json" && Shown.PrettyDocument is not null && !Shown.IsLarge ? RequestTabViewModel.PrettyJson(Shown._raw) : null;
            if (text is not null) await File.WriteAllTextAsync(file, text);
            else await File.WriteAllBytesAsync(file, data.Body);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            await Views.Dialogs.ErrorAsync(ex.Message);
        }
    }

    static string Extension(string? contentType) => (contentType ?? "").ToLowerInvariant() switch
    {
        var c when c.Contains("json") => ".json",
        var c when c.Contains("html") => ".html",
        var c when c.Contains("xml") => ".xml",
        var c when c.Contains("png") => ".png",
        var c when c.Contains("jpeg") || c.Contains("jpg") => ".jpg",
        var c when c.Contains("gif") => ".gif",
        var c when c.Contains("svg") => ".svg",
        var c when c.Contains("webp") => ".webp",
        var c when c.Contains("pdf") => ".pdf",
        var c when c.StartsWith("text/", StringComparison.Ordinal) || c.Length == 0 => ".txt",
        _ => ".bin",
    };

    /// <summary>Clipboard writes fail when another process holds the clipboard; retrying is the user's call.</summary>
    internal static void Copy(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    // NOTE: showing the formatted document still costs one UI-thread step that grows with its line count (AvalonEdit indexes every
    // line when a document is attached): ~150 ms for a 10 MB body. It's opt-in; Tree and the JSON filter stay smooth at that size.
    [RelayCommand]
    async Task FormatAnyway()
    {
        var raw = _raw;
        var ui = Thread.CurrentThread;
        var doc = await Task.Run(() => RequestTabViewModel.PrettyJson(raw) is { } json ? Document(json, ui) : null);
        IsLarge = false;
        if (doc is null) return;
        PrettyDocument = doc;
        Language = "Json";
    }

    const int MaxLine = 1024;

    /// <summary>
    /// AvalonEdit lays out a whole line at once, so a minified multi-MB body on one line freezes the UI.
    /// Lines longer than <see cref="MaxLine"/> are broken for display only (copy from Raw shows the breaks; the saved body is untouched).
    /// </summary>
    // NOTE: hard breaks rather than a custom visual-line splitter; Save as example and scripts still see the original body.
    internal static string DisplayLines(string text)
    {
        var run = 0;
        var needed = false;
        foreach (var c in text)
        {
            run = c == '\n' ? 0 : run + 1;
            if (run > MaxLine) { needed = true; break; }
        }
        if (!needed) return text;
        var sb = new System.Text.StringBuilder(text.Length + text.Length / MaxLine + 1);
        run = 0;
        foreach (var c in text)
        {
            if (c == '\n') run = 0;
            else if (++run > MaxLine) { sb.Append('\n'); run = 1; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    internal static string Ms(TimeSpan t) => t.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
    };
}

/// <summary>One script console line; "[warn] ..." / "[error] ..." / "[info] ..." prefixes pick the level.</summary>
public sealed record ConsoleLine(string Text, string Level)
{
    public static ConsoleLine From(string text) => new(text, text switch
    {
        _ when text.StartsWith("[error]", StringComparison.Ordinal) => "error",
        _ when text.StartsWith("[warn]", StringComparison.Ordinal) => "warn",
        _ when text.StartsWith("[info]", StringComparison.Ordinal) => "info",
        _ => "log",
    });
}

/// <summary>A cookie from one Set-Cookie header of this response.</summary>
public sealed record ResponseCookie(string Name, string Value, string Domain, string Path, string Expires, bool HttpOnly, bool Secure, string SameSite)
{
    public static ResponseCookie Parse(string header)
    {
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        var (name, value) = Pair(parts[0]);
        string domain = "", path = "", expires = "", sameSite = "";
        bool httpOnly = false, secure = false;
        foreach (var part in parts.Skip(1))
        {
            var (k, v) = Pair(part);
            switch (k.ToLowerInvariant())
            {
                case "domain": domain = v; break;
                case "path": path = v; break;
                case "expires": expires = v; break;
                case "max-age": expires = expires.Length == 0 ? $"in {v} s" : expires; break;
                case "httponly": httpOnly = true; break;
                case "secure": secure = true; break;
                case "samesite": sameSite = v; break;
            }
        }
        return new(name, value, domain, path, expires, httpOnly, secure, sameSite);

        static (string, string) Pair(string s) => s.IndexOf('=') is var i and >= 0 ? (s[..i].Trim(), s[(i + 1)..].Trim()) : (s.Trim(), "");
    }
}
