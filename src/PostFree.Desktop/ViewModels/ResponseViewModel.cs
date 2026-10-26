using System.Globalization;
using PostFree.Core.Http;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

/// <summary>Immutable view of one run result; replaced wholesale on each send.</summary>
public sealed class ResponseViewModel
{
    public ResponseViewModel(RunResult result)
    {
        Data = result.Response;
        Error = result.Error;
        Tests = result.Tests;
        Console = result.Console;
        if (Data is null) return;

        StatusCode = Data.StatusCode;
        StatusText = $"{Data.StatusCode} {Data.ReasonPhrase}".Trim();
        Time = Data.Elapsed.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";
        Size = FormatSize(Data.Body.Length);
        Headers = Data.Headers;
        Raw = Data.BodyText;
        var ct = Data.ContentType ?? "";
        var json = RequestTabViewModel.PrettyJson(Raw);
        (Pretty, Language) = json is not null ? (json, "Json")
            : ct.Contains("html", StringComparison.OrdinalIgnoreCase) ? (Raw, "HTML")
            : ct.Contains("xml", StringComparison.OrdinalIgnoreCase) ? (Raw, "XML")
            : (Raw, "");
    }

    ResponseViewModel(string error)
    {
        Error = error;
        Tests = [];
        Console = [];
    }

    public static ResponseViewModel FromError(string error) => new(error);

    public ResponseData? Data { get; }
    public string? Error { get; }
    public int StatusCode { get; }
    public string StatusText { get; } = "Error";
    public string Time { get; } = "";
    public string Size { get; } = "";
    public string Raw { get; } = "";
    public string Pretty { get; } = "";
    /// <summary>AvalonEdit highlighting name for <see cref="Pretty"/>.</summary>
    public string Language { get; } = "";
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = [];
    public IReadOnlyList<TestResult> Tests { get; }
    public IReadOnlyList<string> Console { get; }
    public string TestsHeader => Tests.Count == 0 ? "Tests" : $"Tests ({Tests.Count(t => t.Passed)}/{Tests.Count})";

    static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
    };
}
