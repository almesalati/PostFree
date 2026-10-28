using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>A request's response schema for one status, edited as text in an example's Schema tab.</summary>
public sealed partial class ResponseSchemaViewModel : ObservableObject
{
    /// <summary>"200", "2XX" or "default".</summary>
    [ObservableProperty] public partial string Status { get; set; } = "200";

    [ObservableProperty] public partial string Text { get; set; } = "";

    public static ResponseSchemaViewModel From(ResponseSchema s) => new()
    {
        Status = s.Status,
        // Stored JSON comes back with its file's indentation: shown re-indented. A string is text that wasn't valid JSON yet.
        Text = s.Schema.ValueKind switch
        {
            JsonValueKind.String => s.Schema.GetString()!,
            JsonValueKind.Undefined => "",
            _ => RequestTabViewModel.PrettyJson(s.Schema.GetRawText()) ?? s.Schema.GetRawText(),
        },
    };

    public ResponseSchema ToModel()
    {
        JsonElement schema;
        try
        {
            using var doc = JsonDocument.Parse(Text);
            schema = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Kept as typed, as a JSON string, until it is valid JSON.
            var quoted = "\"" + JsonEncodedText.Encode(Text, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\"";
            using var doc = JsonDocument.Parse(quoted);
            schema = doc.RootElement.Clone();
        }
        return new() { Status = Status.Trim(), Schema = schema };
    }
}
