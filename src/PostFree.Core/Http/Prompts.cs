using PostFree.Core.Model;

namespace PostFree.Core.Http;

/// <summary>
/// One <c>{{$prompt "Label" [default=value] [secret] [remember]}}</c> in a request: asked when the request is sent.
/// The same label in several places is one field.
/// </summary>
public sealed record PromptField(string Label, string? Default, bool Secret, bool Remember);

/// <summary>Asks the user for <paramref name="fields"/> before <paramref name="requestName"/> is sent.
/// Returns the values by label, or null when the user cancelled (the send is aborted).</summary>
public delegate Task<IReadOnlyDictionary<string, string>?> PromptHandler(string requestName, IReadOnlyList<PromptField> fields, CancellationToken ct);

public static class Prompts
{
    /// <summary>Every distinct prompt in <paramref name="text"/>, in order of first appearance.</summary>
    public static IReadOnlyList<PromptField> Find(string? text) => [];

    /// <summary>Every distinct prompt the request would resolve when sent: URL, params, headers, body (all modes), auth
    /// (including inherited auth), WebSocket and gRPC fields.</summary>
    public static IReadOnlyList<PromptField> Find(RequestItem request) => [];
}
