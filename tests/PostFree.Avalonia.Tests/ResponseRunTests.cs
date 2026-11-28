using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>What a send adds to the response pane: the Visualize view, the original of a script-changed response, the Request section.</summary>
[Collection(nameof(SmokeTests))] // the last picked body views are static
public sealed class ResponseRunTests
{
    static ResponseData Data(int status, string body, string? contentType = "application/json") =>
        new(status, "OK", [new("X-Status", status.ToString(System.Globalization.CultureInfo.InvariantCulture))], Encoding.UTF8.GetBytes(body),
            TimeSpan.FromMilliseconds(1), contentType) { RequestUrl = "https://api.example.com/items" };

    static ResponseViewModel Run(ResponseData data, ResponseData? original = null, string? visualizer = null) =>
        new(new RunResult(new RequestItem { Name = "Items" }, data, [], [], null) { OriginalResponse = original, Visualizer = visualizer });

    [Fact]
    public void Visualize_is_offered_and_selected_only_with_a_visualizer()
    {
        var plain = Run(Data(200, "[]"));
        Assert.False(plain.HasVisualizer);
        var before = plain.BodyView;

        var visualized = Run(Data(200, "[]"), visualizer: "<table><tr><td>1</td></tr></table><script>pf.getData(x => x)</script>");
        Assert.True(visualized.HasVisualizer);
        Assert.Equal(ResponseViewModel.VisualizeView, visualized.BodyView);
        Assert.Equal("<table><tr><td>1</td></tr></table>", visualized.VisualizerHtml);

        visualized.BodyView = ResponseViewModel.VisualizeView; // picked again: still not the next response's view
        Assert.Equal(before, Run(Data(200, "[]")).BodyView);
    }

    [Fact]
    public void A_transformed_response_shows_its_original_on_demand()
    {
        var response = Run(Data(200, """{"changed":true}"""), original: Data(500, """{"raw":true}"""));
        Assert.True(response.IsTransformed);
        Assert.Equal("Transformed by script", response.TransformedLabel);
        Assert.Same(response, response.Shown);

        response.ShowOriginal = true;
        Assert.Equal(500, response.Shown.StatusCode);
        Assert.Equal("""{"raw":true}""", response.Shown.BodyText);
        Assert.Equal("500", Assert.Single(response.FilteredHeaders).Value);
        Assert.Equal("Original response", response.TransformedLabel);

        response.ShowOriginal = false;
        Assert.Equal(200, response.Shown.StatusCode);
        Assert.False(Run(Data(200, "{}")).IsTransformed);
    }

    [Fact]
    public void Request_section_shows_what_was_sent_and_hides_without_it()
    {
        var sent = Data(200, "{}") with
        {
            SentMethod = "POST",
            SentHeaders = [new("Content-Type", "application/json"), new("Authorization", "Bearer t")],
            SentBody = """{"name":"pen","qty":2}""",
        };
        var response = Run(sent, original: Data(200, "{}"));
        Assert.True(response.HasRequest);
        Assert.Equal("POST https://api.example.com/items", response.RequestLine);
        Assert.Equal(2, response.SentHeaders.Count);
        Assert.Equal("Json", response.SentBodyLanguage);
        Assert.Contains("\n", response.SentBodyDocument!.Text, StringComparison.Ordinal); // pretty-printed

        Assert.False(Run(Data(200, "{}")).HasRequest); // history entries, restored sessions
        Assert.False(Run(sent with { SentBody = null }).HasSentBody);

        // The original (recorded without what was sent) has no Request section: leaving it shows the body.
        response.Section = ResponseViewModel.RequestSection;
        response.ShowOriginal = true;
        Assert.Equal(ResponseViewModel.BodySection, response.Section);
    }
}
