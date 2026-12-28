using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PostFree.Core.CodeGen;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Import;

/// <summary>
/// cURL command ↔ <see cref="RequestItem"/>. Parses bash, cmd (<c>^</c>) and PowerShell (<c>`</c>) flavored commands,
/// e.g. the output of a browser's "Copy as cURL".
/// </summary>
public static partial class CurlConverter
{
    /// <summary>True when <paramref name="text"/> starts with a curl invocation (for "paste a cURL command into the URL box").</summary>
    public static bool LooksLikeCurl(string? text) => text is not null && CurlStart().IsMatch(text);

    /// <summary>True when the first line that isn't blank or a comment starts a curl command (a script of them).</summary>
    internal static bool LooksLikeScript(string text)
    {
        foreach (var line in text.AsSpan().EnumerateLines())
            if (line.Trim() is { IsEmpty: false } t && t[0] != '#') return CurlStart().IsMatch(t);
        return false;
    }

    /// <summary>
    /// The curl commands of a script, each starting on a line of its own (never one inside quotes), with the comment line right above
    /// it as its name.
    /// </summary>
    internal static List<(string? Name, List<string> Args)> ParseScript(string script)
    {
        var text = Unwrap(script);
        List<(string? Name, List<string> Args)> commands = [];
        var command = new StringBuilder();
        string? name = null, comment = null;
        void End()
        {
            if (command.Length > 0) commands.Add((name, Split(command.ToString())));
            command.Clear();
        }
        var lineStart = true;
        for (var i = 0; i < text.Length; i++)
        {
            if (lineStart)
            {
                lineStart = false;
                var end = text.IndexOf('\n', i);
                var line = text.AsSpan(i, (end < 0 ? text.Length : end) - i).Trim();
                if (line is ['#', ..])
                {
                    End();
                    comment = line.StartsWith("#!") ? null : NonBlank(line.TrimStart('#').Trim().ToString());
                    if (end < 0) break;
                    (i, lineStart) = (end, true);
                    continue;
                }
                if (CurlStart().IsMatch(line))
                {
                    End();
                    name = comment;
                    command.Append(' ');
                }
                comment = null;
            }
            var from = i;
            switch (text[i])
            {
                case '\\' when i + 1 < text.Length: i++; break;
                case '\'':
                    var ansi = i > 0 && text[i - 1] == '$';
                    for (i++; i < text.Length && text[i] != '\''; i++) if (ansi && text[i] == '\\') i++;
                    break;
                case '"':
                    for (i++; i < text.Length && text[i] != '"'; i++) if (text[i] == '\\') i++;
                    break;
                case '\n': lineStart = true; break;
            }
            if (command.Length > 0) command.Append(text, from, Math.Min(i + 1, text.Length) - from); // lines before the first command are left out
        }
        End();
        return commands;

        static string? NonBlank(string s) => s.Length is > 0 and <= 120 ? s : null;
    }

    /// <summary>The request a curl command would send. Throws <see cref="FormatException"/> when there is no URL.</summary>
    public static RequestItem Parse(string command) => Parse(Tokenize(command));

    internal static RequestItem Parse(List<string> args)
    {
        if (args.Count == 0 || !CurlStart().IsMatch(args[0])) throw new FormatException("Not a curl command.");

        string? method = null, url = null, user = null;
        bool get = false, head = false, digest = false, ntlm = false;
        List<string> data = [];
        List<KeyValue> headers = [], form = [];
        var urlencodedOnly = true; // every -d was --data-urlencode or looked like k=v

        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            string Value()
            {
                if (i + 1 >= args.Count) throw new FormatException($"Missing value for {arg}.");
                return args[++i];
            }

            // --long=value and -Xvalue forms.
            string? inline = null;
            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.IndexOf('=') is var eq and > 2)
                (arg, inline) = (arg[..eq], arg[(eq + 1)..]);
            else if (arg.Length > 2 && arg[0] == '-' && arg[1] != '-' && ShortWithValue.Contains(arg[1]))
                (arg, inline) = (arg[..2], arg[2..]);
            string V() => inline ?? Value();

            switch (arg)
            {
                case "-X" or "--request": method = V().ToUpperInvariant(); break;
                case "-H" or "--header": AddHeader(headers, V()); break;
                case "-A" or "--user-agent": headers.Add(new KeyValue { Key = "User-Agent", Value = V() }); break;
                case "-e" or "--referer": headers.Add(new KeyValue { Key = "Referer", Value = V() }); break;
                case "-b" or "--cookie": headers.Add(new KeyValue { Key = "Cookie", Value = V() }); break;
                case "-d" or "--data" or "--data-ascii" or "--data-raw" or "--data-binary":
                    var d = V();
                    data.Add(d);
                    if (!FormPair().IsMatch(d)) urlencodedOnly = false;
                    break;
                case "--data-urlencode": data.Add(UrlEncodeData(V())); break;
                case "--json":
                    data.Add(V());
                    urlencodedOnly = false;
                    headers.Add(new KeyValue { Key = "Content-Type", Value = "application/json" });
                    headers.Add(new KeyValue { Key = "Accept", Value = "application/json" });
                    break;
                case "-F" or "--form" or "--form-string": form.Add(FormField(V(), arg == "--form-string")); break;
                case "-u" or "--user": user = V(); break;
                case "--url": url = V(); break;
                case "-G" or "--get": get = true; break;
                case "-I" or "--head": head = true; break;
                case "--digest": digest = true; break;
                case "--ntlm": ntlm = true; break;
                // NOTE: TLS, compression, redirect and output flags have no per-request setting here; they're accepted and ignored.
                case "--compressed" or "-k" or "--insecure" or "-L" or "--location" or "-s" or "--silent" or "-S" or "--show-error"
                    or "-v" or "--verbose" or "-i" or "--include" or "-f" or "--fail" or "--http1.1" or "--http2" or "-#": break;
                default:
                    if (arg.StartsWith('-') && arg.Length > 1)
                    {
                        if (inline is null && ValueFlags.Contains(arg)) i++; // skip the flag's value
                    }
                    else url ??= arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(url)) throw new FormatException("The curl command has no URL.");
        if (!url.Contains("://", StringComparison.Ordinal) && !url.StartsWith("{{", StringComparison.Ordinal)) url = "http://" + url;

        var request = new RequestItem { Url = url };
        if (get && data.Count > 0)
        {
            request.Url += (url.Contains('?') ? "&" : "?") + string.Join('&', data);
            data.Clear();
        }
        request.Method = method ?? (head ? "HEAD" : data.Count > 0 || form.Count > 0 ? "POST" : "GET");

        var contentType = headers.LastOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        if (form.Count > 0)
        {
            request.Body = new RequestBody { Mode = BodyMode.FormData, Form = form };
        }
        else if (data.Count > 0)
        {
            var body = string.Join('&', data);
            var trimmed = body.TrimStart();
            var json = contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
                || (contentType.Length == 0 && (trimmed.StartsWith('{') || trimmed.StartsWith('[')) && IsJson(body));
            if (json)
                request.Body = new RequestBody { Mode = BodyMode.Json, Raw = body };
            else if (contentType.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) || (contentType.Length == 0 && urlencodedOnly))
                request.Body = new RequestBody { Mode = BodyMode.FormUrlEncoded, Form = ParseForm(body) };
            else
                request.Body = new RequestBody { Mode = BodyMode.Raw, Raw = body };
        }

        // Auth: -u, or an Authorization header we understand, becomes the request's auth.
        if (user is not null)
        {
            var colon = user.IndexOf(':');
            request.Auth = Credentials(digest ? AuthType.Digest : ntlm ? AuthType.Ntlm : AuthType.Basic,
                colon < 0 ? user : user[..colon], colon < 0 ? "" : user[(colon + 1)..]);
        }
        else if (headers.FindLast(h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) is { } authHeader
            && AuthFromHeader(authHeader.Value) is { } auth)
        {
            request.Auth = auth;
            headers.Remove(authHeader);
        }
        request.Headers = headers;
        return request;
    }

    /// <summary>The request as a bash curl command (variables resolved through <paramref name="vars"/> when given).</summary>
    public static string ToCurl(RequestItem request, VariableContext? vars = null) => CodeGenerator.Generate(request, vars, CodeTarget.Curl);

    // ---- Tokenizing ----

    /// <summary>Splits a shell command into arguments: quotes, backslash escapes and line continuations (<c>\</c>, <c>^</c>, <c>`</c>).</summary>
    internal static List<string> Tokenize(string command) => Split(Unwrap(command));

    /// <summary>The text with cmd's and PowerShell's own escapes and line continuations undone.</summary>
    static string Unwrap(string command)
    {
        var text = command.Replace("\r\n", "\n");
        // cmd.exe: ^ escapes the next character (a browser's "Copy as cURL (cmd)" wraps everything in ^"...^").
        if (text.Contains("^\n", StringComparison.Ordinal) || text.Contains("^\"", StringComparison.Ordinal))
            text = CaretEscape().Replace(text, "$1");
        // PowerShell: backtick line continuations, and `" inside double quotes.
        if (text.Contains("`\n", StringComparison.Ordinal))
            text = text.Replace("`\n", " ", StringComparison.Ordinal).Replace("`\"", "\\\"", StringComparison.Ordinal);
        return text;
    }

    static List<string> Split(string text)
    {
        List<string> args = [];
        var sb = new StringBuilder();
        var inArg = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '\\' when i + 1 < text.Length && text[i + 1] == '\n':
                    i++; // bash line continuation
                    break;
                case '\\' when i + 1 < text.Length:
                    sb.Append(text[++i]);
                    inArg = true;
                    break;
                case '\'':
                    // Bash $'...' (ANSI-C quoting) keeps \n, \t, \' escapes; plain '...' is literal.
                    var ansi = sb.Length > 0 && sb[^1] == '$' && i > 0 && text[i - 1] == '$';
                    if (ansi) sb.Length--;
                    for (i++; i < text.Length && text[i] != '\''; i++)
                    {
                        if (ansi && text[i] == '\\' && i + 1 < text.Length)
                            sb.Append(text[++i] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', var e => e });
                        else sb.Append(text[i]);
                    }
                    inArg = true;
                    break;
                case '"':
                    for (i++; i < text.Length && text[i] != '"'; i++)
                    {
                        if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\' or '$' or '`') i++;
                        sb.Append(text[i]);
                    }
                    inArg = true;
                    break;
                case ' ' or '\t' or '\n':
                    if (inArg) args.Add(sb.ToString());
                    sb.Clear();
                    inArg = false;
                    break;
                default:
                    sb.Append(c);
                    inArg = true;
                    break;
            }
        }
        if (inArg) args.Add(sb.ToString());
        return args;
    }

    // ---- Helpers ----

    static void AddHeader(List<KeyValue> headers, string header)
    {
        var colon = header.IndexOf(':');
        if (colon <= 0) return; // "-H 'X-Foo;'" (send empty) and malformed headers are skipped
        headers.Add(new KeyValue { Key = header[..colon].Trim(), Value = header[(colon + 1)..].Trim() });
    }

    /// <summary>curl's --data-urlencode forms: <c>content</c>, <c>=content</c>, <c>name=content</c>.</summary>
    static string UrlEncodeData(string value)
    {
        var eq = value.IndexOf('=');
        return eq switch
        {
            < 0 => Uri.EscapeDataString(value),
            0 => Uri.EscapeDataString(value[1..]),
            _ => value[..eq] + "=" + Uri.EscapeDataString(value[(eq + 1)..]),
        };
    }

    static KeyValue FormField(string field, bool literal)
    {
        var eq = field.IndexOf('=');
        var (key, value) = eq < 0 ? (field, "") : (field[..eq], field[(eq + 1)..]);
        if (literal) return new KeyValue { Key = key, Value = value };
        var file = value.StartsWith('@');
        if (file) value = value[1..];
        // ;type=... / ;filename=... (only ;type is kept). NOTE: a text value that itself contains ";type=" is cut there, as curl does.
        var type = value.IndexOf(";type=", StringComparison.OrdinalIgnoreCase);
        string? contentType = type < 0 ? null : value[(type + 6)..].Split(';')[0].Trim();
        var semi = file ? value.IndexOf(';') : type;
        return new KeyValue { Key = key, Value = semi < 0 ? value : value[..semi], IsFile = file, ContentType = contentType is { Length: > 0 } ? contentType : null };
    }

    static List<KeyValue> ParseForm(string body) =>
    [
        .. body.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            var eq = p.IndexOf('=');
            static string D(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));
            return eq < 0 ? new KeyValue { Key = D(p) } : new KeyValue { Key = D(p[..eq]), Value = D(p[(eq + 1)..]) };
        }),
    ];

    static AuthConfig? AuthFromHeader(string value)
    {
        var space = value.IndexOf(' ');
        if (space < 0) return null;
        var (scheme, rest) = (value[..space], value[(space + 1)..].Trim());
        if (scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            return new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = rest } };
        if (!scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(rest));
            var colon = decoded.IndexOf(':');
            return colon < 0 ? null : Credentials(AuthType.Basic, decoded[..colon], decoded[(colon + 1)..]);
        }
        catch (FormatException) { return null; }
    }

    static AuthConfig Credentials(AuthType type, string user, string password) =>
        new() { Type = type, Values = { [AuthKeys.Username] = user, [AuthKeys.Password] = password } };

    static bool IsJson(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Short options whose value may be attached (<c>-XPOST</c>).</summary>
    const string ShortWithValue = "XHdFuAebo";

    /// <summary>Flags we ignore but whose value must be skipped so it isn't taken for the URL.</summary>
    static readonly HashSet<string> ValueFlags =
    [
        "-o", "--output", "-m", "--max-time", "--connect-timeout", "-w", "--write-out", "--retry", "-x", "--proxy", "--cacert",
        "--cert", "-E", "--key", "-c", "--cookie-jar", "-r", "--range", "-T", "--upload-file", "-K", "--config", "--limit-rate",
        "--resolve", "--interface", "-U", "--proxy-user", "--max-redirs", "-y", "-Y", "--retry-delay", "--retry-max-time",
    ];

    [GeneratedRegex(@"^\s*curl(\.exe)?(\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CurlStart();

    [GeneratedRegex(@"\^(.|\n)")]
    private static partial Regex CaretEscape();

    [GeneratedRegex(@"^[^=&\s{}\[\]]+=[^&]*(&[^=&\s{}\[\]]+=[^&]*)*$")]
    private static partial Regex FormPair();
}
