using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICSharpCode.AvalonEdit.Document;
using PostFree.Core.Http;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// One run result, replaced wholesale on each send. Built off the UI thread: pretty-printing and the editor documents are made
/// there and handed to <c>owner</c> (the UI thread). Bodies over <see cref="LargeBody"/> are shown raw, unhighlighted, until "Format anyway".
/// </summary>
public sealed partial class ResponseViewModel : ObservableObject
{
    public const int LargeBody = 2 * 1024 * 1024;

    readonly Thread? _owner;
    readonly string _raw = "";

    public ResponseViewModel(RunResult result, Thread? owner = null) : this(result.Response, result.Error, result.Tests, result.Console, owner) { }

    public ResponseViewModel(ResponseData? data, string? error, IReadOnlyList<TestResult> tests, IReadOnlyList<string> console, Thread? owner = null)
    {
        _owner = owner;
        Data = data;
        Error = error;
        Tests = tests;
        Console = console;
        if (data is null) return;

        StatusCode = data.StatusCode;
        StatusText = $"{data.StatusCode} {data.ReasonPhrase}".Trim();
        Time = Ms(data.Elapsed);
        Ttfb = data.TimeToFirstByte is { } ttfb ? $"TTFB {Ms(ttfb)}" : "";
        Size = FormatSize(data.Body.Length);
        Headers = data.Headers;
        _raw = data.BodyText;
        RawDocument = Document(_raw);
        IsLarge = data.Body.Length > LargeBody;
        var ct = data.ContentType ?? "";
        var json = IsLarge ? null : RequestTabViewModel.PrettyJson(_raw);
        (PrettyDocument, Language) = json is not null ? (Document(json), "Json")
            : IsLarge ? (RawDocument, "")
            : ct.Contains("html", StringComparison.OrdinalIgnoreCase) ? (RawDocument, "HTML")
            : ct.Contains("xml", StringComparison.OrdinalIgnoreCase) ? (RawDocument, "XML")
            : (RawDocument, "");
    }

    public static ResponseViewModel FromError(string error) => new(null, error, [], []);

    /// <summary>A document owned by the UI thread (AvalonEdit checks thread access), even when built on the pool.</summary>
    TextDocument Document(string text)
    {
        var doc = new TextDocument(DisplayLines(text)) { UndoStack = { SizeLimit = 0 } };
        if (_owner is not null && _owner != Thread.CurrentThread) doc.SetOwnerThread(_owner);
        return doc;
    }

    public ResponseData? Data { get; }
    public string? Error { get; }
    public int StatusCode { get; }
    public string StatusText { get; } = "Error";
    public string Time { get; } = "";
    /// <summary>"TTFB 12 ms" when the engine measured time to first byte.</summary>
    public string Ttfb { get; } = "";
    public string Size { get; } = "";
    public TextDocument? RawDocument { get; }
    [ObservableProperty] public partial TextDocument? PrettyDocument { get; private set; }
    /// <summary>AvalonEdit highlighting name for <see cref="PrettyDocument"/>.</summary>
    [ObservableProperty] public partial string Language { get; private set; } = "";
    /// <summary>Over <see cref="LargeBody"/>: shown raw until <see cref="FormatAnywayCommand"/>.</summary>
    [ObservableProperty] public partial bool IsLarge { get; private set; }
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = [];
    public IReadOnlyList<TestResult> Tests { get; }
    public IReadOnlyList<string> Console { get; }
    public string TestsHeader => Tests.Count == 0 ? "Tests" : $"Tests ({Tests.Count(t => t.Passed)}/{Tests.Count})";

    [RelayCommand]
    async Task FormatAnyway()
    {
        var raw = _raw;
        var ui = Thread.CurrentThread;
        var doc = await Task.Run(() =>
        {
            if (RequestTabViewModel.PrettyJson(raw) is not { } json) return null;
            var d = new TextDocument(json) { UndoStack = { SizeLimit = 0 } };
            d.SetOwnerThread(ui);
            return d;
        });
        IsLarge = false;
        if (doc is null) return;
        PrettyDocument = doc;
        Language = "Json";
        IsLarge = false;
    }

    const int MaxLine = 4096;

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

    static string Ms(TimeSpan t) => t.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";

    static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
    };
}
