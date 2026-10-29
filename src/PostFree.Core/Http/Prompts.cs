using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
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

public static partial class Prompts
{
    public const string Name = "$prompt";
    /// <summary>The label of a <c>{{$prompt}}</c> without one.</summary>
    public const string DefaultLabel = "Value";
    /// <summary>What a secret answer is replaced with in recorded URLs, console lines and errors.</summary>
    public const string Mask = "••••••••";

    /// <summary>Every distinct prompt in <paramref name="text"/>, in order of first appearance.</summary>
    public static IReadOnlyList<PromptField> Find(string? text)
    {
        List<PromptField> found = [];
        Collect(text, found);
        return found;
    }

    /// <summary>Every distinct prompt the request would resolve when sent: URL, params, headers, body (all modes), auth
    /// (including inherited auth), WebSocket and gRPC fields.</summary>
    public static IReadOnlyList<PromptField> Find(RequestItem request) => Find(request, null);

    /// <summary>As <see cref="Find(RequestItem)"/>, minus prompts already answered in <see cref="VariableContext.Prompts"/>. When a
    /// variable value holds a prompt, fields are resolved with <paramref name="vars"/> first so the prompt is found there too.
    /// Without any <c>$prompt</c> in the request or the variables this is a substring scan that allocates nothing.</summary>
    public static IReadOnlyList<PromptField> Find(RequestItem request, VariableContext? vars)
    {
        var nested = vars is not null && Mentioned(vars);
        return nested || Walk(request, HasMarker) ? Collect(request, vars, nested) : Array.Empty<PromptField>();
    }

    /// <summary>The slow path, apart so its closure isn't allocated on every send.</summary>
    static List<PromptField> Collect(RequestItem request, VariableContext? vars, bool nested)
    {
        List<PromptField> found = [];
        Walk(request, text =>
        {
            if (nested ? text.Contains("{{", StringComparison.Ordinal) : HasMarker(text)) Collect(nested ? vars!.Resolve(text) : text, found);
            return false;
        });
        if (vars is not null) found.RemoveAll(f => vars.Prompts.ContainsKey(f.Label));
        return found;
    }

    static bool HasMarker(string text) => text.Contains(Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether any variable value mentions <c>$prompt</c> (a prompt reached through <c>{{name}}</c>).</summary>
    static bool Mentioned(VariableContext vars)
    {
        foreach (var scope in (ReadOnlySpan<Dictionary<string, string>>)[vars.Local, vars.Data, vars.Environment, vars.Collection, vars.Globals])
            foreach (var v in scope.Values)
                if (HasMarker(v)) return true;
        return false;
    }

    /// <summary>
    /// Calls <paramref name="visit"/> on each non-empty request field the senders resolve (<see cref="HttpEngine"/>,
    /// <see cref="WebSocketSession"/>, <c>GrpcSession</c>, <see cref="SocketIoSession"/>) until it returns true. Plain loops, so a send without prompts allocates nothing.
    /// NOTE: kept in step with the senders by hand; a field a sender starts resolving must be added here too.
    /// </summary>
    static bool Walk(RequestItem r, Func<string, bool> visit)
    {
        bool V(string? s) => !string.IsNullOrEmpty(s) && visit(s);
        if (V(r.Url)) return true;
        foreach (var h in r.Headers)
            if (h.Enabled && !string.IsNullOrWhiteSpace(h.Key) && (V(h.Key) || V(h.Value))) return true;

        TreeItem? item = r; // EffectiveAuth without its fallback allocation
        while (item is not null && item.Auth.Type == AuthType.Inherit) item = item.Parent;
        if (item is not null)
            foreach (var key in AuthFields(item.Auth.Type))
                if (V(item.Auth.Get(key))) return true;

        switch (r.Kind)
        {
            case RequestKind.WebSocket when r.WebSocket is { } ws:
                foreach (var s in ws.Subprotocols) if (V(s)) return true;
                foreach (var s in ws.Messages) if (V(s)) return true;
                return false;
            case RequestKind.Grpc when r.Grpc is { } g:
                if (V(g.Service) || V(g.Method) || V(g.Message)) return true;
                foreach (var p in g.ProtoFiles) if (V(p)) return true;
                foreach (var p in g.ImportPaths ?? []) if (V(p)) return true;
                return false;
            case RequestKind.SocketIo when r.SocketIo is { } sio: // the composer's event and args prompt when emitted
                return V(sio.Namespace) || V(sio.Path) || V(sio.Auth);
            case RequestKind.Mqtt when r.Mqtt is { } m: // the connect's fields; the composer is resolved (and prompts) when published
                if (V(m.ClientId)) return true;
                foreach (var s in m.Subscriptions) if (s.Enabled && V(s.Topic)) return true;
                return m.Will is { } will && Walk(will, visit);
            case RequestKind.Http or RequestKind.GraphQL or RequestKind.Sse:
                var body = r.Body;
                if (r.Kind == RequestKind.GraphQL || body.Mode == BodyMode.GraphQL) return V(body.Raw) || V(body.GraphQLVariables);
                switch (body.Mode)
                {
                    case BodyMode.Raw or BodyMode.Json: return V(body.Raw) || V(body.ContentType);
                    case BodyMode.Binary: return V(body.FilePath) || V(body.ContentType);
                    case BodyMode.FormUrlEncoded or BodyMode.FormData:
                        foreach (var f in body.Form)
                            if (f.Enabled && !string.IsNullOrEmpty(f.Key) && (V(f.Key) || V(f.Value) || body.Mode == BodyMode.FormData && V(f.ContentType)))
                                return true;
                        return false;
                }
                return false;
        }
        return false;
    }

    /// <summary>An MQTT message's resolved fields (the composer when published, the last will on connect).</summary>
    public static IReadOnlyList<PromptField> Find(MqttMessageSettings message)
    {
        List<PromptField> found = [];
        Walk(message, text =>
        {
            Collect(text, found);
            return false;
        });
        return found;
    }

    static bool Walk(MqttMessageSettings m, Func<string, bool> visit)
    {
        bool V(string? s) => !string.IsNullOrEmpty(s) && visit(s);
        if (V(m.Topic) || V(m.Payload) || V(m.ContentType)) return true;
        foreach (var p in m.UserProperties ?? []) if (p.Enabled && (V(p.Key) || V(p.Value))) return true;
        return false;
    }

    static readonly string[] BasicFields = [AuthKeys.Username, AuthKeys.Password], BearerFields = [AuthKeys.Token],
        ApiKeyFields = [AuthKeys.Key, AuthKeys.Value, AuthKeys.In], CredentialFields = [AuthKeys.Username, AuthKeys.Password, AuthKeys.Domain],
        OAuth2Fields = [AuthKeys.AccessToken, AuthKeys.GrantType, AuthKeys.AuthUrl, AuthKeys.TokenUrl, AuthKeys.ClientId,
            AuthKeys.ClientSecret, AuthKeys.Scope, AuthKeys.RedirectUri, AuthKeys.Username, AuthKeys.Password];

    static string[] AuthFields(AuthType type) => type switch
    {
        AuthType.Basic => BasicFields,
        AuthType.Bearer => BearerFields,
        AuthType.ApiKey => ApiKeyFields,
        AuthType.Digest or AuthType.Ntlm => CredentialFields,
        AuthType.OAuth2 => OAuth2Fields,
        _ => [],
    };

    static void Collect(string? text, List<PromptField> found)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains(Name, StringComparison.OrdinalIgnoreCase)) return;
        foreach (var m in VariableContext.VarPattern().EnumerateMatches(text))
            if (Parse(text.AsSpan(m.Index + 2, m.Length - 4).ToString()) is { } p && !found.Exists(f => f.Label == p.Label))
                found.Add(p);
    }

    /// <summary>
    /// The prompt in a token's inner text (<c>$prompt "One-time code" default=123 secret</c>), or null when it isn't one.
    /// Quotes (double or single) keep spaces, as in <see cref="FakeData.Split"/>; <c>default=</c> takes a quoted or bare value;
    /// <c>secret</c> and <c>remember</c> are bare flags. The first other argument is the label; anything else is ignored.
    /// </summary>
    public static PromptField? Parse(string inner)
    {
        inner = inner.Trim();
        if (!inner.StartsWith(Name, StringComparison.OrdinalIgnoreCase) || inner.Length > Name.Length && !char.IsWhiteSpace(inner[Name.Length]))
            return null;
        string? label = null, value = null;
        bool secret = false, remember = false;
        foreach (Match a in ArgPattern().Matches(inner, Name.Length))
        {
            var quoted = a.Groups["q"].Success;
            var text = quoted ? a.Groups["q"].Value : a.Groups["w"].Value;
            if (a.Groups["key"].Success)
            {
                if (a.Groups["key"].Value.Equals("default", StringComparison.OrdinalIgnoreCase)) value ??= text;
            }
            else if (!quoted && text.Equals("secret", StringComparison.OrdinalIgnoreCase)) secret = true;
            else if (!quoted && text.Equals("remember", StringComparison.OrdinalIgnoreCase)) remember = true;
            else label ??= text;
        }
        return new(string.IsNullOrWhiteSpace(label) ? DefaultLabel : label, value, secret, remember);
    }

    /// <summary><paramref name="text"/> with every non-empty secret (and its URL-escaped form) replaced by <see cref="Mask"/>.</summary>
    // NOTE: plain substring replacement, so a very short secret also masks unrelated matches. Fine for codes and passwords.
    public static string? MaskSecrets(string? text, IReadOnlyCollection<string> secrets)
    {
        if (string.IsNullOrEmpty(text) || secrets.Count == 0) return text;
        foreach (var s in secrets.Where(s => s.Length > 0).OrderByDescending(s => s.Length))
        {
            text = text.Replace(s, Mask, StringComparison.Ordinal);
            // As a URL, JSON (a GraphQL body) or HTML (a visualizer template) escapes it.
            foreach (var escaped in (string[])[Uri.EscapeDataString(s), JsonEncodedText.Encode(s).ToString(), WebUtility.HtmlEncode(s)])
                if (escaped != s) text = text.Replace(escaped, Mask, StringComparison.Ordinal);
        }
        return text;
    }

    /// <summary><c>key=value</c> (value quoted or bare), a quoted argument, or a bare word.</summary>
    [GeneratedRegex("""(?:(?<key>[A-Za-z]+)=)?(?:"(?<q>[^"]*)"?|'(?<q>[^']*)'?|(?<w>[^\s"']+))""")]
    private static partial Regex ArgPattern();
}
