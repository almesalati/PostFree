using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// One run result, replaced wholesale on each send. Built off the UI thread: pretty-printing and the editor documents are made
/// there and handed to <c>owner</c> (the UI thread). Bodies over <see cref="FormatLimit"/> are shown raw, unhighlighted, until "Format anyway".
/// The instance on the tab is the latest response; a past one picked from the history is shown through <see cref="Shown"/>
/// (ResponseViewModel.History.cs). JSON filter: ResponseViewModel.Filter.cs; tree and preview: ResponseViewModel.Tree.cs.
/// </summary>
public sealed partial class ResponseViewModel : ObservableObject
{
    /// <summary>The default of <see cref="Preferences.FormatLimitMb"/>, and the size a plugin's viewer asks first from.</summary>
    public const int LargeBody = 2 * 1024 * 1024;
    static int FormatLimit => (AppSettings.Current?.Preferences.FormatLimitMb * 1024 * 1024) ?? LargeBody;

    /// <summary>Response sections (outer tabs) and body views (inner tabs), as tab indexes.</summary>
    public const int BodySection = 0, HeadersSection = 1, CookiesSection = 2, TestsSection = 3, ConsoleSection = 4, RequestSection = 5, HistorySection = 6;
    public const int PrettyView = 0, RawView = 1, TreeView = 2, PreviewView = 3, VisualizeView = 4;
    /// <summary>Plugin viewers come after the built-in body views: <see cref="PluginViewers"/> from here on.</summary>
    public const int FirstPluginView = 5;

    /// <summary>
    /// The body view last picked by the user, on an image or PDF and on any other body: the next response of that sort opens in it
    /// too (<see cref="InitialView"/>). Images and PDFs start in Preview.
    /// </summary>
    static int _lastBodyView, _lastPreviewView = PreviewView;
    readonly bool _ready;

    readonly Thread? _owner;
    readonly string _raw = "";

    /// <summary>A send's result: also its visualizer (selected when set) and, when a script changed the response, the original.</summary>
    public ResponseViewModel(RunResult result, Thread? owner = null) : this(result.Response, result.Error, result.Tests, result.Console, owner)
    {
        if (result.OriginalResponse is { } original) Original = new ResponseViewModel(original, null, [], [], owner);
        if (result.Visualizer is not { } html) return;
        VisualizerHtml = WithoutScripts().Replace(html, "");
        BodyView = VisualizeView;
    }

    public ResponseViewModel(ResponseData? data, string? error, IReadOnlyList<TestResult> tests, IReadOnlyList<string> console, Thread? owner = null)
    {
        _owner = owner;
        Data = data;
        Error = error;
        Hint = Diagnosis.For(error, data);
        Tests = tests;
        ConsoleLines = [.. console.Select(ConsoleLine.From)];
        ConsoleLines.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ConsoleHeader));
        Kind = data is null ? BodyKind.Empty : ContentSniffer.Detect(data.ContentType, data.Body);
        BodyView = InitialView(Kind);
        _ready = true;
        TestsHeader = tests.Count == 0 ? "Tests" : $"Tests {tests.Count(t => t.Passed)}/{tests.Count}";
        FilteredTests = tests;
        if (data is null)
        {
            if (IsCancelled) StatusText = "Cancelled";
            return;
        }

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
        (HasRequest, RequestLine, SentHeaders) = (data.SentMethod is not null || data.SentHeaders is not null || data.SentBody is not null,
            $"{data.SentMethod} {data.RequestUrl}".Trim(), data.SentHeaders ?? []);
        _raw = data.BodyText;
        RawDocument = Document(_raw, owner);
        IsLarge = data.Body.Length > FormatLimit;
        var json = IsLarge ? null : RequestTabViewModel.PrettyJson(_raw);
        IsJson = json is not null || IsLarge && _raw.AsSpan().TrimStart() is ['{' or '[', ..];
        IsImage = Kind == BodyKind.Image;
        IsHtml = Kind == BodyKind.Html;
        (PrettyDocument, Language) = json is not null ? (Document(json, owner), "Json")
            : IsLarge ? (RawDocument, "")
            : IsHtml ? (RawDocument, "HTML")
            : Kind is BodyKind.Xml or BodyKind.Svg ? (RawDocument, "XML")
            : (RawDocument, "");
    }

    public static ResponseViewModel FromError(string error) => new(null, error, [], []);

    /// <summary>A document owned by the UI thread (AvalonEdit checks thread access), even when built on the pool.</summary>
    internal static TextDocument Document(string text, Thread? owner)
    {
        var doc = new TextDocument(DisplayLines(text, out var breaks)) { UndoStack = { SizeLimit = 0 } };
        if (breaks.Length > 0) DisplayBreaks.AddOrUpdate(doc, breaks);
        if (owner is not null && owner != Thread.CurrentThread) doc.SetOwnerThread(owner);
        return doc;
    }

    /// <summary>Offsets of the line breaks <see cref="DisplayLines(string)"/> added to a document (ascending).</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextDocument, int[]> DisplayBreaks = [];

    /// <summary>
    /// Text of a document range as the body has it: without the display breaks, so a long token copied from the response
    /// (a JWT, a base64 value) stays intact. Null when the range holds no display break (its text is the source's own).
    /// </summary>
    internal static string? TextWithoutDisplayBreaks(TextDocument document, int offset, int length)
    {
        if (!DisplayBreaks.TryGetValue(document, out var breaks)) return null;
        var (from, to) = (Index(offset), Index(offset + length));
        if (from == to) return null;
        var text = document.GetText(offset, length);
        var sb = new System.Text.StringBuilder(length - (to - from));
        var last = offset;
        for (var i = from; i < to; last = breaks[i++] + 1) sb.Append(text, last - offset, breaks[i] - last);
        return sb.Append(text, last - offset, offset + length - last).ToString();

        int Index(int at)
        {
            var i = Array.BinarySearch(breaks, at);
            return i < 0 ? ~i : i;
        }
    }

    public ResponseData? Data { get; }
    public string? Error { get; }
    /// <summary>What probably went wrong and what to try, for a failed send or a suspicious response (<see cref="Diagnosis"/>).</summary>
    public string? Hint { get; }
    public int StatusCode { get; }
    public string StatusText { get; } = "Error";
    /// <summary>The user cancelled the send: a neutral state, not an error.</summary>
    public bool IsCancelled => Data is null && Error == RequestRunner.CancelledMessage;
    /// <summary>The send failed (shown as an error line); a cancel isn't a failure.</summary>
    public bool IsFailed => Error is not null && !IsCancelled;
    /// <summary>The status code for the pill's color; null (secondary text) for a cancelled send.</summary>
    public int? StatusTone => IsCancelled ? null : StatusCode;
    /// <summary>Why the Body tab has nothing to show (no response, or an empty body); null when it has a body or a visualizer.</summary>
    public string? NoBodyTitle => Data is { Body.Length: > 0 } || VisualizerHtml is not null ? null
        : Data is null ? "No response"
        : "Empty body";
    public string NoBodyHint => Data is not null ? "The server sent no body. Its status, headers and cookies are in their tabs."
        : IsCancelled ? "The request was cancelled before a response arrived. Send it again to see one."
        : "The request failed before a response arrived. The message above says why.";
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
    /// <summary>Over <see cref="FormatLimit"/>: shown raw until <see cref="FormatAnywayCommand"/>.</summary>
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

    /// <summary>Outer tab: Body / Headers / Cookies / Tests / Console / Request / History.</summary>
    [ObservableProperty] public partial int Section { get; set; }
    /// <summary>Body tab: Pretty / Raw / Tree / Preview / Visualize.</summary>
    [ObservableProperty] public partial int BodyView { get; set; }
    partial void OnBodyViewChanged(int value)
    {
        if (!_ready || value is < PrettyView or >= VisualizeView) return; // a visualizer or a plugin's viewer applies to this response: never the next one's view, and picking a viewer once doesn't activate its plugin on every response after
        if (Kind is BodyKind.Image or BodyKind.Pdf) _lastPreviewView = value;
        else _lastBodyView = value;
    }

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
    /// <summary>"Console 3" once a script logged, so output is noticed without opening the tab.</summary>
    public string ConsoleHeader => ConsoleLines.Count == 0 ? "Console" : $"Console {ConsoleLines.Count}";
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
        if (await Ui.PickSaveFileAsync("Save response", "response" + Shown.Extension, "All files|*.*") is not { } path) return;
        try { await File.WriteAllBytesAsync(path, data.Body); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Ui.AlertAsync("PostFree", ex.Message); }
    }

    [RelayCommand]
    async Task OpenExternal()
    {
        if (Shown.Data is not { } data) return;
        try
        {
            var file = Path.Combine(TempFolder(), $"response-{DateTime.Now:yyyyMMdd-HHmmss-fff}{Shown.Extension}");
            var shown = Shown;
            var text = shown.Language == "Json" && shown.PrettyDocument is not null && !shown.IsLarge ? RequestTabViewModel.PrettyJson(shown._raw)
                : shown.IsHtml ? ForBrowser(shown._raw, data.RequestUrl) : null;
            if (text is not null) await File.WriteAllTextAsync(file, text);
            else await File.WriteAllBytesAsync(file, data.Body);
            if (!await Ui.OpenFileAsync(file)) await Ui.AlertAsync("PostFree", $"No app could open {Path.GetFileName(file)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Ui.AlertAsync("PostFree", ex.Message);
        }
    }

    static bool _tempCleanup;

    /// <summary>Temp folder for bodies opened in other apps; emptied when the app exits (files still open elsewhere stay).</summary>
    static string TempFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PostFree");
        Directory.CreateDirectory(dir);
        if (!_tempCleanup)
        {
            _tempCleanup = true;
            Ui.OnExit(() =>
            {
                foreach (var file in Directory.EnumerateFiles(dir, "response-*"))
                    try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            });
        }
        return dir;
    }

    string Extension => Data is { } data ? ContentSniffer.Extension(Kind, data.ContentType, data.Body) : ".txt";

    internal static void Copy(string text) => _ = Ui.CopyTextAsync(text);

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
    /// Lines longer than <see cref="MaxLine"/> are broken for display only: copying from the editor drops the breaks again
    /// (<see cref="TextWithoutDisplayBreaks"/>), and the saved body is untouched. Measured with word wrap on, one 4K-character line
    /// already takes ~45 ms to lay out and an 8K one ~110 ms, so the limit stays low.
    /// </summary>
    // NOTE: hard breaks rather than a custom visual-line splitter: a long string reads as two lines and Find doesn't match across
    // a break. A splitter (VisualLineElementGenerator) would remove both.
    internal static string DisplayLines(string text) => DisplayLines(text, out _);

    static string DisplayLines(string text, out int[] offsets)
    {
        var breaks = 0;
        for (var rest = text.AsSpan(); ;)
        {
            var nl = rest.IndexOf('\n');
            var line = nl < 0 ? rest.Length : nl;
            if (line > MaxLine) breaks += (line - 1) / MaxLine;
            if (nl < 0) break;
            rest = rest[(nl + 1)..];
        }
        offsets = breaks == 0 ? [] : new int[breaks];
        return breaks == 0 ? text : string.Create(text.Length + breaks, (text, offsets), Fill);

        static void Fill(Span<char> dest, (string Text, int[] Offsets) state)
        {
            var (length, k) = (dest.Length, 0);
            for (var rest = state.Text.AsSpan(); ;)
            {
                var nl = rest.IndexOf('\n');
                var line = rest[..(nl < 0 ? rest.Length : nl)];
                for (; line.Length > MaxLine; line = line[MaxLine..], dest = dest[(MaxLine + 1)..])
                {
                    line[..MaxLine].CopyTo(dest);
                    dest[MaxLine] = '\n';
                    state.Offsets[k++] = length - dest.Length + MaxLine;
                }
                line.CopyTo(dest);
                dest = dest[line.Length..];
                if (nl < 0) return;
                dest[0] = '\n';
                dest = dest[1..];
                rest = rest[(nl + 1)..];
            }
        }
    }

    /// <summary>"850 ms"; from a second on "1.25 s", easier to read than "1250 ms".</summary>
    internal static string Ms(TimeSpan t) => t.TotalMilliseconds < 999.5
        ? t.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms"
        : t.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + " s";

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
