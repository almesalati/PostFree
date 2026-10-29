using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PostFree.Core.Tools;

/// <summary>
/// An absolute URL split into its RFC 3986 parts, kept raw (as typed) so <see cref="ToString"/> gives the input back unchanged
/// and an edit touches only the part it names.
/// </summary>
public sealed partial class UrlParts
{
    public string Scheme { get; set; } = "";
    public bool HasAuthority { get; set; }
    /// <summary>Raw user name, null when there is no userinfo.</summary>
    public string? User { get; set; }
    /// <summary>Raw password, null when the userinfo has no <c>:</c>.</summary>
    public string? Password { get; set; }
    public string Host { get; set; } = "";
    /// <summary>Raw port digits, empty when absent.</summary>
    public string Port { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>Raw query pairs in order (repeated keys kept); a null value is a key without <c>=</c>. Null when there is no <c>?</c>.</summary>
    public List<(string Key, string? Value)>? Query { get; set; }
    /// <summary>Raw fragment, null when there is no <c>#</c>.</summary>
    public string? Fragment { get; set; }

    [GeneratedRegex(@"^(?<scheme>[A-Za-z][A-Za-z0-9+.\-]*):(?://(?<auth>[^/?#]*))?(?<path>[^?#]*)(?:\?(?<query>[^#]*))?(?:#(?<frag>.*))?$", RegexOptions.Singleline)]
    private static partial Regex UriPattern();

    [GeneratedRegex("%[0-9a-f]{2}", RegexOptions.IgnoreCase)]
    private static partial Regex PercentPattern();

    public static UrlParts Parse(string text)
    {
        var m = UriPattern().Match(text.Trim());
        if (!m.Success) throw new FormatException("Not an absolute URL: add a scheme such as https://");
        var u = new UrlParts { Scheme = m.Groups["scheme"].Value, Path = m.Groups["path"].Value };
        if (m.Groups["auth"].Success)
        {
            u.HasAuthority = true;
            var auth = m.Groups["auth"].Value;
            var at = auth.LastIndexOf('@');
            if (at >= 0)
            {
                var info = auth[..at];
                var colon = info.IndexOf(':');
                (u.User, u.Password) = colon < 0 ? (info, null) : (info[..colon], info[(colon + 1)..]);
                auth = auth[(at + 1)..];
            }
            if (auth.StartsWith('['))
            {
                var close = auth.IndexOf(']');
                if (close < 0) throw new FormatException("IPv6 host is missing its closing ]");
                u.Host = auth[..(close + 1)];
                if (close + 1 < auth.Length)
                {
                    if (auth[close + 1] != ':') throw new FormatException("Unexpected text after the IPv6 host");
                    u.Port = auth[(close + 2)..];
                }
            }
            else
            {
                var colon = auth.LastIndexOf(':');
                (u.Host, u.Port) = colon < 0 ? (auth, "") : (auth[..colon], auth[(colon + 1)..]);
            }
            if (u.Port.Length > 0 && (!int.TryParse(u.Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port > 65535))
                throw new FormatException($"Invalid port '{u.Port}'");
        }
        if (m.Groups["query"].Success) u.Query = QueryString.SplitRaw(m.Groups["query"].Value);
        if (m.Groups["frag"].Success) u.Fragment = m.Groups["frag"].Value;
        return u;
    }

    /// <summary>The port a client connects to when none is given, or null for schemes without one.</summary>
    public static int? DefaultPort(string scheme) => scheme.ToLowerInvariant() switch
    {
        "http" or "ws" => 80,
        "https" or "wss" => 443,
        "ftp" => 21,
        "ssh" or "sftp" => 22,
        "smtp" => 25,
        "ldap" => 389,
        "ldaps" => 636,
        "mqtt" => 1883,
        "mqtts" => 8883,
        "redis" => 6379,
        "postgres" or "postgresql" => 5432,
        "mysql" => 3306,
        "mongodb" => 27017,
        "amqp" => 5672,
        _ => null,
    };

    public int? EffectivePort => Port.Length > 0 ? int.Parse(Port, CultureInfo.InvariantCulture) : DefaultPort(Scheme);

    /// <summary>The host without IPv6 brackets.</summary>
    public string BareHost => Host.StartsWith('[') ? Host[1..^1] : Host;

    bool IsIp => Host.StartsWith('[') || IPAddress.TryParse(Host, out _);

    /// <summary>The host in ASCII (punycode) form; an IP or an invalid name comes back as-is.</summary>
    public string AsciiHost
    {
        get
        {
            if (IsIp || Host.Length == 0) return Host;
            try { return new IdnMapping().GetAscii(Host); }
            catch (ArgumentException) { return Host; }
        }
    }

    /// <summary>The host in Unicode form (punycode labels decoded).</summary>
    public string UnicodeHost
    {
        get
        {
            if (IsIp || Host.Length == 0) return Host;
            try { return new IdnMapping().GetUnicode(Host); }
            catch (ArgumentException) { return Host; }
        }
    }

    /// <summary>Decoded path segments (the leading empty one dropped).</summary>
    public IReadOnlyList<string> Segments =>
        Path.Length == 0 ? [] : [.. Path.Split('/').Skip(Path.StartsWith('/') ? 1 : 0).Select(s => Decode(s, false))];

    /// <summary>Lowercases scheme and host, drops the default port, removes dot segments, uppercases percent escapes and sorts the
    /// query by decoded key (stable, so repeated keys keep their order).</summary>
    public void Normalize()
    {
        Scheme = Scheme.ToLowerInvariant();
        Host = Host.ToLowerInvariant();
        if (Port.Length > 0 && int.Parse(Port, CultureInfo.InvariantCulture) == DefaultPort(Scheme)) Port = "";
        Path = PercentPattern().Replace(RemoveDotSegments(Path), m => m.Value.ToUpperInvariant());
        if (HasAuthority && Path.Length == 0 && DefaultPort(Scheme) is not null) Path = "/";
        if (Query is not null)
            Query = [.. Query.OrderBy(p => Decode(p.Key, true), StringComparer.Ordinal)];
    }

    /// <summary>Sets <paramref name="key"/> (plain text) to <paramref name="value"/>: the first occurrence is replaced, later ones
    /// removed, or the pair appended.</summary>
    public void SetParam(string key, string value)
    {
        Query ??= [];
        var pair = (Uri.EscapeDataString(key), (string?)Uri.EscapeDataString(value));
        var first = Query.FindIndex(p => Decode(p.Key, true) == key);
        if (first < 0) { Query.Add(pair); return; }
        Query[first] = pair;
        for (var i = Query.Count - 1; i > first; i--)
            if (Decode(Query[i].Key, true) == key) Query.RemoveAt(i);
    }

    public void RemoveParam(string key) => Query?.RemoveAll(p => Decode(p.Key, true) == key);

    public string Origin => $"{Scheme.ToLowerInvariant()}://{Host.ToLowerInvariant()}{(Port.Length > 0 && EffectivePort != DefaultPort(Scheme) ? ":" + Port : "")}";

    public override string ToString()
    {
        var sb = new StringBuilder(Scheme).Append(':');
        if (HasAuthority)
        {
            sb.Append("//");
            if (User is not null)
            {
                sb.Append(User);
                if (Password is not null) sb.Append(':').Append(Password);
                sb.Append('@');
            }
            sb.Append(Host);
            if (Port.Length > 0) sb.Append(':').Append(Port);
        }
        sb.Append(Path);
        if (Query is not null) sb.Append('?').Append(QueryString.JoinRaw(Query));
        if (Fragment is not null) sb.Append('#').Append(Fragment);
        return sb.ToString();
    }

    /// <summary>RFC 3986 §5.2.4: resolves <c>.</c> and <c>..</c> segments.</summary>
    public static string RemoveDotSegments(string path)
    {
        if (!path.Contains('.', StringComparison.Ordinal)) return path;
        var leading = path.StartsWith('/');
        var parts = path.Split('/');
        var stack = new List<string>(parts.Length);
        for (var i = leading ? 1 : 0; i < parts.Length; i++)
        {
            var seg = parts[i];
            var last = i == parts.Length - 1;
            if (seg is "." or "..")
            {
                if (seg == ".." && stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                if (last) stack.Add("");
                continue;
            }
            stack.Add(seg);
        }
        return (leading ? "/" : "") + string.Join('/', stack);
    }

    /// <summary>Percent-decodes; <paramref name="plus"/> also turns <c>+</c> into a space (query strings, forms).</summary>
    public static string Decode(string s, bool plus) => Uri.UnescapeDataString(plus ? s.Replace('+', ' ') : s);
}

/// <summary>Query strings and form bodies: raw pairs, and conversion to and from JSON.</summary>
public static class QueryString
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static List<(string Key, string? Value)> SplitRaw(string query)
    {
        var list = new List<(string, string?)>();
        foreach (var part in query.Split('&'))
        {
            if (part.Length == 0) continue;
            var eq = part.IndexOf('=');
            list.Add(eq < 0 ? (part, null) : (part[..eq], part[(eq + 1)..]));
        }
        return list;
    }

    internal static string JoinRaw(List<(string Key, string? Value)> pairs) =>
        string.Join('&', pairs.Select(p => p.Value is null ? p.Key : p.Key + "=" + p.Value));

    /// <summary>The query of a URL, or the text itself without a leading <c>?</c>; the fragment is dropped.</summary>
    public static string QueryPart(string text)
    {
        text = text.Trim();
        var q = text.IndexOf('?');
        if (q >= 0 && (q == 0 || text.Contains("://", StringComparison.Ordinal) || text.StartsWith('/'))) text = text[(q + 1)..];
        var hash = text.IndexOf('#');
        return hash >= 0 ? text[..hash] : text;
    }

    /// <summary>Decoded pairs in order.</summary>
    public static List<(string Key, string? Value)> Parse(string text) =>
        [.. SplitRaw(QueryPart(text)).Select(p => (UrlParts.Decode(p.Key, true), p.Value is null ? null : UrlParts.Decode(p.Value, true)))];

    /// <summary>
    /// Query → JSON object: repeated keys become arrays, a key without <c>=</c> null. With <paramref name="brackets"/>, <c>a[b]=1</c>
    /// nests and <c>a[]=1</c> appends to an array.
    /// NOTE: numeric indices (<c>a[0]</c>) become object keys, not array positions; qs-style index arrays would need a second pass.
    /// </summary>
    public static string ToJson(string text, bool brackets)
    {
        var root = new JsonObject();
        foreach (var (key, value) in Parse(text))
        {
            var open = key.IndexOf('[');
            if (!brackets || open <= 0 || !key.EndsWith(']'))
            {
                Put(root, key, value);
                continue;
            }
            // a[b][] → path a, b, "": each step's slot holds an object, or an array when the next key is "" (append).
            string[] path = [key[..open], .. key[(open + 1)..^1].Split("][")];
            JsonNode parent = root;
            for (var i = 0; ; i++)
            {
                var name = path[i];
                if (i == path.Length - 1)
                {
                    if (parent is JsonArray list) list.Add(value);
                    else Put((JsonObject)parent, name, value);
                    break;
                }
                var wantArray = path[i + 1].Length == 0;
                JsonNode child;
                if (parent is JsonArray arr) arr.Add(child = wantArray ? new JsonArray() : new JsonObject());
                else
                {
                    var obj = (JsonObject)parent;
                    child = obj[name] ?? (obj[name] = wantArray ? new JsonArray() : new JsonObject());
                }
                if (wantArray ? child is not JsonArray : child is not JsonObject)
                    throw new FormatException($"'{name}' is used both as a value and as {(wantArray ? "a list" : "an object")}");
                parent = child;
            }
        }
        return root.ToJsonString(Indented);
    }

    static void Put(JsonObject obj, string key, string? value)
    {
        switch (obj[key])
        {
            case null when !obj.ContainsKey(key): obj[key] = value; break;
            case JsonArray arr: arr.Add(value); break;
            case var old:
                obj.Remove(key);
                obj[key] = new JsonArray(old, value);
                break;
        }
    }

    /// <summary>
    /// JSON object → query string: arrays become repeated keys, null a bare key. With <paramref name="brackets"/>, nested objects
    /// become <c>a[b]=</c> and arrays <c>a[]=</c>; without, a nested object is sent as its JSON text.
    /// </summary>
    public static string FromJson(string json, bool brackets)
    {
        if (JsonNode.Parse(json) is not JsonObject obj) throw new FormatException("Expected a JSON object");
        var pairs = new List<string>();
        foreach (var (name, value) in obj) Write(pairs, Uri.EscapeDataString(name), value, brackets);
        return string.Join('&', pairs);
    }

    static void Write(List<string> pairs, string key, JsonNode? node, bool brackets)
    {
        switch (node)
        {
            case null: pairs.Add(key); break;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    var item = arr[i];
                    if (!brackets && item is JsonArray or JsonObject) pairs.Add(key + "=" + Uri.EscapeDataString(item.ToJsonString()));
                    else Write(pairs, !brackets ? key : item is JsonObject ? key + "[" + i.ToString(CultureInfo.InvariantCulture) + "]" : key + "[]", item, brackets);
                }
                break;
            case JsonObject o when brackets:
                foreach (var (name, value) in o) Write(pairs, key + "[" + Uri.EscapeDataString(name) + "]", value, true);
                break;
            case JsonObject o: pairs.Add(key + "=" + Uri.EscapeDataString(o.ToJsonString())); break;
            default:
                pairs.Add(key + "=" + Uri.EscapeDataString(node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString()));
                break;
        }
    }
}
