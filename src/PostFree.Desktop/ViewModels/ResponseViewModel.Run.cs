using CommunityToolkit.Mvvm.ComponentModel;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// What a send adds beyond the response: the Visualize body view (pf.visualizer.set), the original response when a post-response
/// script changed it (shown through <see cref="Shown"/> while <see cref="ShowOriginal"/>), and the Request section (what was sent).
/// History entries have the Request section only.
/// </summary>
public sealed partial class ResponseViewModel
{
    // ---- Visualize ----

    /// <summary>The visualizer's HTML without scripts and frames (the renderer runs none), else null.</summary>
    public string? VisualizerHtml { get; }
    public bool HasVisualizer => VisualizerHtml is not null;

    // ---- Transformed by a script ----

    /// <summary>The response as received, when a post-response script changed it (this instance is the changed one).</summary>
    public ResponseViewModel? Original { get; }
    public bool IsTransformed => Original is not null;

    /// <summary>Shows <see cref="Original"/> instead of the changed response (status, headers and body).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Shown), nameof(FilteredHeaders), nameof(TransformedLabel))]
    public partial bool ShowOriginal { get; set; }
    public string TransformedLabel => ShowOriginal ? "Original response" : "Transformed by script";

    partial void OnShowOriginalChanged(bool value) => OnShownChanged();

    /// <summary>The shown response changed (a history entry, the original): rerun the filter; leave views it doesn't have.</summary>
    void OnShownChanged()
    {
        if (FilterText.Length > 0) _ = RunFilterAsync(FilterText);
        if ((BodyView == VisualizeView && !Shown.HasVisualizer) || (BodyView >= FirstPluginView && BodyView - FirstPluginView >= Shown.PluginViewers.Count)) BodyView = InitialView(Shown.Kind);
        if (Section == RequestSection && !Shown.HasRequest) Section = BodySection;
    }

    // ---- Plugin viewers ----

    /// <summary>Extra body views for this response's Content-Type, each a tab after <see cref="VisualizeView"/>. Read when the Body tab first shows, from manifests, on the UI thread: never while a response is built,
    /// and nothing of a plugin runs until its tab is picked.</summary>
    public IReadOnlyList<PluginViewerChoice> PluginViewers => field ??= PluginService.Current?.ViewersFor(Data) ?? [];

    // ---- Request (as sent) ----

    /// <summary>The send recorded what went out (method, headers or body); restored sessions didn't. History entries have it with credentials masked.</summary>
    public bool HasRequest { get; }
    /// <summary>"POST https://…": the method and the URL as sent.</summary>
    public string RequestLine { get; } = "";
    public IReadOnlyList<KeyValuePair<string, string>> SentHeaders { get; } = [];
    /// <summary>The text body as sent (pretty JSON when it is JSON), or null when there was none. Built when the Request section
    /// first shows it, not on every send (at most 64 KB: <see cref="HttpEngine.MaxSentBody"/>).</summary>
    public TextDocument? SentBodyDocument => SentBody?.Document;
    public string SentBodyLanguage => SentBody?.Language ?? "";
    public bool HasSentBody => Data?.SentBody is { Length: > 0 };

    (TextDocument Document, string Language)? SentBody => field ??= Data?.SentBody is { Length: > 0 } sent
        ? RequestTabViewModel.PrettyJson(sent) is { } pretty ? (Document(pretty, null), "Json") : (Document(sent, null), "")
        : null;
}
