using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Core.Scripting;

public enum CompletionKind { Property, Method, Variable, Header, JsonPath, Snippet }

/// <summary>
/// One suggestion. Accepting it replaces the script from <see cref="CompletionResult.Start"/> up to the caret with
/// <see cref="Insert"/> and puts the caret at <see cref="Caret"/> (an index into <see cref="Insert"/>).
/// </summary>
public sealed record CompletionItem(string Label, CompletionKind Kind, string Insert, int Caret, string? Signature, string? Doc);

/// <summary>Ranked suggestions; <see cref="Start"/> is where the word being completed starts (the caret when nothing is typed yet).</summary>
public sealed record CompletionResult(int Start, IReadOnlyList<CompletionItem> Items)
{
    public static CompletionResult Empty { get; } = new(0, []);
}

/// <summary>What the script can see: stage, variable names per scope, the last response. Snapshot it on the UI thread, complete anywhere.</summary>
public sealed class CompletionContext
{
    public ScriptStage Stage { get; init; }
    public IReadOnlyCollection<string> Environment { get; init; } = [];
    public IReadOnlyCollection<string> Collection { get; init; } = [];
    public IReadOnlyCollection<string> Globals { get; init; } = [];
    public IReadOnlyCollection<string> Local { get; init; } = [];
    /// <summary>Iteration data of a collection run (<c>pm.iterationData</c>).</summary>
    public IReadOnlyCollection<string> Data { get; init; } = [];
    public IReadOnlyCollection<string> ResponseHeaders { get; init; } = [];
    /// <summary>Property paths of the last response's JSON body (<see cref="ScriptCompletions.JsonPaths"/>), computed on first use.</summary>
    public Lazy<IReadOnlyList<string>>? ResponseJsonPaths { get; init; }
    /// <summary>Labels accepted recently, most recent first: ranks ties.</summary>
    public IReadOnlyList<string> Recent { get; init; } = [];

    static readonly ConditionalWeakTable<ResponseData, Lazy<IReadOnlyList<string>>> PathCache = new();

    /// <summary>Copies the names out of <paramref name="vars"/>; the response's JSON paths are parsed lazily, once per response.</summary>
    public static CompletionContext For(ScriptStage stage, VariableContext? vars, ResponseData? response = null, IReadOnlyList<string>? recent = null) => new()
    {
        Stage = stage,
        Environment = vars is null ? [] : [.. vars.Environment.Keys],
        Collection = vars is null ? [] : [.. vars.Collection.Keys],
        Globals = vars is null ? [] : [.. vars.Globals.Keys],
        Local = vars is null ? [] : [.. vars.Local.Keys],
        Data = vars is null ? [] : [.. vars.Data.Keys],
        ResponseHeaders = response is null ? [] : [.. response.Headers.Select(h => h.Key).Distinct(StringComparer.OrdinalIgnoreCase)],
        ResponseJsonPaths = response is null ? null : PathCache.GetValue(response, r => new(() => ScriptCompletions.JsonPaths(r.Body))),
        Recent = recent ?? [],
    };
}

/// <summary>
/// The <c>pm.*</c> surface <see cref="ScriptEngine"/> supports (its prelude and <c>__pf_*</c> bindings), plus context-aware completion
/// over it. A small hand-written scanner reads the text before the caret (strings, comments, member chains); no JS parser.
/// </summary>
public static class ScriptCompletions
{
    const int MaxItems = 200;
    const int MaxJsonPaths = 2000;
    const int MaxJsonDepth = 8;
    const int MaxJsonBytes = 4 * 1024 * 1024;

    /// <param name="Signature">Starts with the name; a method's name is followed by "(".</param>
    /// <param name="Returns">Type key in <see cref="Types"/> the member evaluates to, or null when nothing is known past it.</param>
    sealed record Member(string Name, string Signature, string Doc, string? Returns = null, bool PostOnly = false, bool PreBoost = false)
    {
        public bool IsMethod => Signature.Length > Name.Length && Signature[Name.Length] == '(';
        public bool HasArgs => IsMethod && Signature[Name.Length + 1] != ')';
    }

    sealed record Snippet(string Label, string Body, string Doc, bool PostOnly = false, bool PreBoost = false);

    static readonly Member[] ScopeMembers =
    [
        new("get", "get(name: string): string | undefined", "The variable's value, or undefined when it isn't set."),
        new("set", "set(name: string, value: any)", "Sets the variable (non-strings are stored as JSON)."),
        new("has", "has(name: string): boolean", "Whether the variable is set."),
        new("unset", "unset(name: string)", "Removes the variable."),
        new("replaceIn", "replaceIn(text: string): string", "Resolves {{variables}} in text."),
        new("toObject", "toObject(): object", "All variables as a name → value object."),
        new("clear", "clear()", "Removes every variable in this scope."),
    ];

    static readonly Member[] HeaderReads =
    [
        new("get", "get(name: string): string | undefined", "The first enabled header with this name (case-insensitive)."),
        new("has", "has(name: string): boolean", "Whether an enabled header with this name exists."),
        new("toObject", "toObject(): object", "Enabled headers as a name → value object."),
        new("all", "all(): { key, value }[]", "Enabled headers."),
        new("each", "each(fn: (header) => void)", "Calls fn for every enabled header."),
        new("count", "count(): number", "Number of enabled headers."),
    ];

    /// <summary>Query params, form fields and auth parameters: a list like the headers, with case-sensitive names.</summary>
    static readonly Member[] ParamList =
    [
        new("get", "get(key: string): string | undefined", "The value of the first enabled entry with this key.", PreBoost: true),
        new("has", "has(key: string): boolean", "Whether an enabled entry with this key exists.", PreBoost: true),
        new("upsert", "upsert(entry: { key, value })", "Sets the entry's value, or appends it.", PreBoost: true),
        new("add", "add(entry: { key, value })", "Appends an entry (keeps existing ones with this key).", PreBoost: true),
        new("remove", "remove(key: string | (entry) => boolean)", "Removes every entry with this key (or matching the predicate).", PreBoost: true),
        new("toObject", "toObject(): object", "Enabled entries as a key → value object."),
        new("all", "all(): { key, value }[]", "Enabled entries."),
        new("each", "each(fn: (entry) => void)", "Calls fn for every enabled entry."),
        new("count", "count(): number", "Number of enabled entries."),
    ];

    static readonly Member[] HeaderWrites =
    [
        new("upsert", "upsert(header: { key, value } | 'Key: value')", "Sets the header, replacing an existing one with this name.", PreBoost: true),
        new("add", "add(header: { key, value } | 'Key: value')", "Adds a header (keeps existing ones with this name).", PreBoost: true),
        new("remove", "remove(name: string)", "Removes every header with this name.", PreBoost: true),
    ];

    static readonly Member[] Assertion =
    [
        new("to", "to: Assertion", "Readable chain word (no effect).", "assertion"),
        new("be", "be: Assertion", "Readable chain word (no effect).", "assertion"),
        new("have", "have: Assertion", "Readable chain word (no effect).", "assertion"),
        new("not", "not: Assertion", "Negates the assertions that follow.", "assertion"),
        new("equal", "equal(value)", "Strict equality (===).", "assertion"),
        new("eql", "eql(value)", "Deep equality of objects and arrays.", "assertion"),
        new("include", "include(value)", "Substring, array element, or object subset.", "assertion"),
        new("property", "property(name: string, value?)", "Has the property (optionally with this value); continues on the property's value.", "assertion"),
        new("a", "a(type: string)", "Type check: 'string', 'number', 'object', 'array', 'null', 'regexp', ...", "assertion"),
        new("an", "an(type: string)", "Alias of a(type).", "assertion"),
        new("above", "above(n: number)", "Greater than n.", "assertion"),
        new("below", "below(n: number)", "Less than n.", "assertion"),
        new("least", "least(n: number)", "Greater than or equal to n.", "assertion"),
        new("most", "most(n: number)", "Less than or equal to n.", "assertion"),
        new("lengthOf", "lengthOf(n: number)", "Has length (or size) n.", "assertion"),
        new("match", "match(re: RegExp)", "The value as text matches the regular expression.", "assertion"),
        new("ok", "ok: Assertion", "Asserts the value is truthy.", "assertion"),
        new("exist", "exist: Assertion", "Asserts the value is neither null nor undefined.", "assertion"),
        new("true", "true: Assertion", "Asserts the value is true.", "assertion"),
        new("false", "false: Assertion", "Asserts the value is false.", "assertion"),
        new("null", "null: Assertion", "Asserts the value is null.", "assertion"),
        new("undefined", "undefined: Assertion", "Asserts the value is undefined.", "assertion"),
        new("empty", "empty: Assertion", "Asserts an empty string, array or object.", "assertion"),
        new("deep", "deep: Assertion", "Readable chain word (no effect).", "assertion"),
        new("is", "is: Assertion", "Readable chain word (no effect).", "assertion"),
        new("and", "and: Assertion", "Readable chain word (no effect).", "assertion"),
        new("has", "has: Assertion", "Readable chain word (no effect).", "assertion"),
        new("with", "with: Assertion", "Readable chain word (no effect).", "assertion"),
        new("that", "that: Assertion", "Readable chain word (no effect).", "assertion"),
        new("which", "which: Assertion", "Readable chain word (no effect).", "assertion"),
        new("been", "been: Assertion", "Readable chain word (no effect).", "assertion"),
        new("at", "at: Assertion", "Readable chain word (no effect).", "assertion"),
        new("of", "of: Assertion", "Readable chain word (no effect).", "assertion"),
        new("same", "same: Assertion", "Readable chain word (no effect).", "assertion"),
        new("does", "does: Assertion", "Readable chain word (no effect).", "assertion"),
        new("equals", "equals(value)", "Alias of equal.", "assertion"),
        new("eq", "eq(value)", "Alias of equal.", "assertion"),
        new("eqls", "eqls(value)", "Alias of eql.", "assertion"),
        new("includes", "includes(value)", "Alias of include.", "assertion"),
        new("contain", "contain(value)", "Alias of include.", "assertion"),
        new("contains", "contains(value)", "Alias of include.", "assertion"),
        new("gt", "gt(n: number)", "Alias of above.", "assertion"),
        new("greaterThan", "greaterThan(n: number)", "Alias of above.", "assertion"),
        new("lt", "lt(n: number)", "Alias of below.", "assertion"),
        new("lessThan", "lessThan(n: number)", "Alias of below.", "assertion"),
        new("gte", "gte(n: number)", "Alias of least.", "assertion"),
        new("lte", "lte(n: number)", "Alias of most.", "assertion"),
        new("matches", "matches(re: RegExp)", "Alias of match.", "assertion"),
    ];

    static readonly Member[] SetNextRequest =
        [new("setNextRequest", "setNextRequest(name: string | null)", "Collection runs: run the named request next (null stops the run).")];

    /// <summary>Member lists by type key. "global" holds what a script sees at the top level.</summary>
    static readonly Dictionary<string, Member[]> Types = new()
    {
        ["global"] =
        [
            new("pm", "pm", "The Postman-compatible scripting API.", "pm"),
            new("console", "console", "Writes to the response's Console tab.", "console"),
            new("btoa", "btoa(text: string): string", "Base64-encodes a Latin-1 string."),
            new("atob", "atob(base64: string): string", "Decodes Base64 to a Latin-1 string."),
            new("postman", "postman", "Legacy API (setNextRequest).", "postman"),
        ],
        ["pm"] =
        [
            new("environment", "environment: VariableScope", "Variables of the active environment.", "environment"),
            new("variables", "variables: VariableScope", "Every scope, narrowest wins (local, data, environment, collection, globals); set writes local.", "variables"),
            new("collectionVariables", "collectionVariables: VariableScope", "Variables of the request's collection.", "collectionVariables"),
            new("globals", "globals: VariableScope", "Workspace-wide global variables.", "globals"),
            new("iterationData", "iterationData: VariableScope", "The current row of a collection run's data file.", "iterationData"),
            new("request", "request: Request", "The request being sent; a pre-request script's changes to it are sent.", "request", PreBoost: true),
            new("response", "response: Response", "The response received.", "response", PostOnly: true),
            new("test", "test(name: string, fn: () => void)", "Records a named test: it passes unless fn throws.", PostOnly: true),
            new("expect", "expect(value): Assertion", "Starts a Chai-style assertion chain.", "assertion", PostOnly: true),
            new("sendRequest", "sendRequest(request: string | { url, method, header, body, auth, timeout }, callback?: (err, res: Response) => void): Promise<Response> | undefined",
                "Sends another request (synchronously); the callback gets the response. Without a callback, returns a promise of it."),
            new("visualizer", "visualizer", "Renders an HTML view of the response from a template and data.", "visualizer", PostOnly: true),
            new("execution", "execution", "Controls the collection run.", "execution"),
        ],
        ["visualizer"] =
        [
            new("set", "set(template: string, data?: object)", "Renders the Handlebars-style template with data ({{x}} escaped, {{{x}}} raw, #each, #if, #unless, #with); the last call wins."),
            new("clear", "clear()", "Removes the visualization."),
        ],
        ["environment"] = ScopeMembers,
        ["variables"] = ScopeMembers,
        ["collectionVariables"] = ScopeMembers,
        ["globals"] = ScopeMembers,
        ["iterationData"] = ScopeMembers,
        ["request"] =
        [
            new("url", "url: Url", "The request URL (a string where one is expected); assign a string to change it.", "url", PreBoost: true),
            new("method", "method: string", "The HTTP method; assign to change it.", PreBoost: true),
            new("headers", "headers: HeaderList", "The request headers.", "requestHeaders", PreBoost: true),
            new("body", "body: RequestBody", "The request body: mode, raw, urlencoded, formdata, file, graphql, update().", "body", PreBoost: true),
            new("auth", "auth: RequestAuth", "The auth used for this send (inherited auth included): type and its parameters.", "auth", PreBoost: true),
        ],
        ["url"] =
        [
            new("query", "query: PropertyList", "The query params; edits rewrite the URL ({{variables}} are kept).", "params", PreBoost: true),
            new("toString", "toString(): string", "The URL as text."),
            new("update", "update(url: string)", "Replaces the whole URL.", PreBoost: true),
            new("getQueryString", "getQueryString(): string", "The enabled query params as text, without '?'."),
        ],
        ["body"] =
        [
            new("mode", "mode: string", "'none', 'raw', 'json', 'urlencoded', 'formdata', 'file' or 'graphql'; assign to change it.", PreBoost: true),
            new("raw", "raw: string | null", "The raw body text (for GraphQL, the query); assign to change it.", PreBoost: true),
            new("urlencoded", "urlencoded: PropertyList", "The form fields (shared with formdata).", "params", PreBoost: true),
            new("formdata", "formdata: PropertyList", "The form fields; add a file part as { key, type: 'file', src } (src relative to the workspace folder).", "params", PreBoost: true),
            new("file", "file: { src } | undefined", "The file body; assign { src } (relative to the workspace folder) to switch to a file body.", PreBoost: true),
            new("graphql", "graphql: { query, variables }", "The GraphQL query and variables; assign to switch to GraphQL.", "graphql", PreBoost: true),
            new("update", "update(body: string | { mode, raw, urlencoded, formdata, file, graphql })", "Changes the body; a string replaces the raw text.", PreBoost: true),
        ],
        ["graphql"] =
        [
            new("query", "query: string", "The GraphQL query.", PreBoost: true),
            new("variables", "variables: string | object", "The variables (an object is sent as JSON).", PreBoost: true),
        ],
        ["auth"] =
        [
            new("type", "type: string", "'noauth', 'basic', 'bearer', 'apikey', 'digest', 'ntlm' or 'oauth2'; 'noauth' removes the auth.", PreBoost: true),
            new("parameters", "parameters(): PropertyList", "The current type's parameters.", "params"),
            new("update", "update(params: { key, value }[] | object, type?: string)", "Sets parameters (and the type, if given).", PreBoost: true),
            new("use", "use(type: string, params: { key, value }[] | object)", "Switches to the type with exactly these parameters.", PreBoost: true),
            new("clear", "clear(type?: string)", "Removes the auth (only if it has this type, when given)."),
            new("bearer", "bearer: PropertyList", "Bearer parameters: token.", "params"),
            new("basic", "basic: PropertyList", "Basic parameters: username, password.", "params"),
            new("apikey", "apikey: PropertyList", "API key parameters: key, value, in ('header' or 'query').", "params"),
        ],
        ["params"] = ParamList,
        ["requestHeaders"] = [.. HeaderWrites, .. HeaderReads],
        ["responseHeaders"] = [.. HeaderWrites, .. HeaderReads],
        ["response"] =
        [
            new("code", "code: number", "The HTTP status code."),
            new("json", "json(): any", "The body parsed as JSON.", "json"),
            new("text", "text(): string", "The body as text."),
            new("headers", "headers: HeaderList", "The response headers; changes show in the response.", "responseHeaders"),
            new("setBody", "setBody(body: string | object)", "Replaces the body shown and seen by later scripts (objects become JSON)."),
            new("setStatus", "setStatus(code: number, reason?: string)", "Replaces the status (the reason defaults to the standard phrase)."),
            new("to", "to", "Response assertions: to.have.status(n), to.have.header(name), to.be.ok.", "responseTo"),
            new("status", "status: string", "The reason phrase, e.g. 'OK'."),
            new("responseTime", "responseTime: number", "Time taken, in milliseconds."),
            new("responseSize", "responseSize: number", "Body size, in bytes."),
        ],
        ["responseTo"] =
        [
            new("have", "have", "status(code) and header(name) assertions.", "responseHave"),
            new("be", "be", "The ok assertion.", "responseBe"),
        ],
        ["responseHave"] =
        [
            new("status", "status(code: number | string)", "Throws unless the status code (or reason phrase) matches."),
            new("header", "header(name: string)", "Throws unless the response has this header."),
        ],
        ["responseBe"] = [new("ok", "ok", "Throws unless the status is 2xx.")],
        ["assertion"] = Assertion,
        ["execution"] = SetNextRequest,
        ["postman"] = SetNextRequest,
        ["console"] =
        [
            new("log", "log(...values)", "Writes the values to the Console tab."),
            new("info", "info(...values)", "Writes the values as [info]."),
            new("warn", "warn(...values)", "Writes the values as [warn]."),
            new("error", "error(...values)", "Writes the values as [error]."),
            new("debug", "debug(...values)", "Writes the values as [debug]."),
        ],
    };

    // $0 marks the caret; continuation lines get the current line's indentation.
    static readonly Snippet[] Snippets =
    [
        new("test status is 200", """
            pm.test("Status code is 200", () => {
                pm.response.to.have.status(200);
            });$0
            """, "A test asserting a 200 status.", PostOnly: true),
        new("test body has property", """
            pm.test("Body has property", () => {
                pm.expect(pm.response.json()).to.have.property("$0");
            });
            """, "A test asserting a property of the JSON body.", PostOnly: true),
        new("save token to environment", """pm.environment.set("token", pm.response.json().$0);""",
            "Stores a value of the JSON body in the active environment.", PostOnly: true),
        new("set header", """pm.request.headers.upsert({ key: "$0", value: "" });""", "Adds or replaces a request header.", PreBoost: true),
        new("sendRequest", """
            pm.sendRequest({
                url: "$0",
                method: "GET",
                header: { Accept: "application/json" },
            }, (err, res) => {
                if (err) { console.error(err.message); return; }
                console.log(res.code, res.text());
            });
            """, "Sends another request and handles its response."),
    ];

    readonly record struct Candidate(CompletionItem Item, bool Boost);

    /// <summary>A step of a member chain such as <c>pm.response.json().data[0]</c>; an index step's name is its quoted key or "".</summary>
    readonly record struct Seg(string Name, bool Call, bool Index);

    /// <summary>Type key reached by a chain; for "json", the property path walked into the response body.</summary>
    readonly record struct TypeRef(string Type, string Path = "");

    enum Lex { Code, LineComment, BlockComment, String, Template }

    // ---- Entry point ----

    /// <summary>Ranked suggestions for the caret: members after <c>.</c>, variable or header names inside the first string argument of
    /// <c>pm.environment.get("</c> and friends, variable names after <c>{{</c> in a string, else top-level names and snippets.
    /// Nothing inside comments or other strings.</summary>
    public static CompletionResult Complete(string script, int caret, CompletionContext ctx)
    {
        caret = Math.Clamp(caret, 0, script.Length);
        var (code, state, stringStart) = Scan(script, caret);
        return state switch
        {
            Lex.Code => InCode(script, code, caret, ctx),
            Lex.String or Lex.Template => InString(script, code, caret, stringStart, ctx),
            _ => CompletionResult.Empty,
        };
    }

    static CompletionResult InCode(string script, char[] code, int caret, CompletionContext ctx)
    {
        var start = caret;
        while (start > 0 && IsIdent(code[start - 1])) start--;
        var prefix = script[start..caret];
        if (prefix.Length > 0 && char.IsDigit(prefix[0])) return CompletionResult.Empty;
        var callFollows = script.AsSpan(caret).TrimStart(' ').StartsWith("(");

        if (start > 0 && code[start - 1] == '.')
        {
            var end = start - 1;
            if (end > 0 && code[end - 1] == '?') end--;
            if (Chain(script, code, end, out var chainStart) is not { } chain
                || Resolve(script, code, CollectionsMarshal.AsSpan(chain), chainStart, ctx, 0) is not { } type)
                return CompletionResult.Empty;
            if (type.Type == "json") return Rank(start, prefix, JsonChildren(type.Path, ctx), ctx);
            return Rank(start, prefix, Members(type.Type, ctx).Select(m => new Candidate(ToItem(m, callFollows), m.PreBoost && ctx.Stage == ScriptStage.PreRequest)), ctx);
        }

        var indent = Indent(script, start);
        var globals = Members("global", ctx).Select(m => new Candidate(ToItem(m, callFollows), false));
        var snippets = Snippets.Where(s => !s.PostOnly || ctx.Stage == ScriptStage.PostResponse)
            .Select(s => new Candidate(ToItem(s, indent), s.PreBoost && ctx.Stage == ScriptStage.PreRequest));
        return Rank(start, prefix, globals.Concat(snippets), ctx);
    }

    static CompletionResult InString(string script, char[] code, int caret, int stringStart, CompletionContext ctx)
    {
        var text = script.AsSpan(stringStart, caret - stringStart);
        var open = text.LastIndexOf("{{");
        if (open >= 0 && text[(open + 2)..].IndexOf("}}") < 0 && text[(open + 2)..].IndexOfAny(" \t\r\n\"'`") < 0)
        {
            var close = script.AsSpan(caret).StartsWith("}}") ? "" : "}}";
            var all = AllVariables(ctx).Select(v => new Candidate(new(v.Name, CompletionKind.Variable, v.Name + close, v.Name.Length, null, v.Scope), false))
                .Concat(FakeData.All.Select(g => new Candidate(new(g.Name, CompletionKind.Variable, g.Name + close, g.Name.Length,
                    g.Args.Length > 0 ? g.Name + " " + g.Args : null, $"{g.Description} ({g.Category})"), false)));
            return Rank(stringStart + open + 2, text[(open + 2)..].ToString(), all, ctx);
        }

        // The first argument of a call: name("…
        var paren = SkipSpaceBack(code, stringStart - 1);
        if (paren == 0 || code[paren - 1] != '(') return CompletionResult.Empty;
        if (Chain(script, code, paren - 1, out var chainStart) is not { Count: >= 2 } chain || chain[^1] is not { Call: false, Index: false } method)
            return CompletionResult.Empty;
        if (Resolve(script, code, CollectionsMarshal.AsSpan(chain)[..^1], chainStart, ctx, 0) is not { } type) return CompletionResult.Empty;

        IEnumerable<(string Name, string Scope)> names = (type.Type, method.Name) switch
        {
            ("environment", "get" or "set" or "has" or "unset") => ctx.Environment.Select(n => (n, "Environment")),
            ("collectionVariables", "get" or "set" or "has" or "unset") => ctx.Collection.Select(n => (n, "Collection")),
            ("globals", "get" or "set" or "has" or "unset") => ctx.Globals.Select(n => (n, "Globals")),
            ("iterationData", "get" or "has") => ctx.Data.Select(n => (n, "Data")),
            ("variables", "get" or "has") => AllVariables(ctx),
            ("variables", "set" or "unset") => ctx.Local.Select(n => (n, "Local")),
            ("responseHeaders", "get" or "has") or ("responseHave", "header") => ctx.ResponseHeaders.Select(n => (n, "Response header")),
            _ => [],
        };
        var kind = type.Type is "responseHeaders" or "responseHave" ? CompletionKind.Header : CompletionKind.Variable;
        var items = names.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .Select(v => new Candidate(new(v.Name, kind, v.Name, v.Name.Length, null, v.Scope), false));
        return Rank(stringStart, text.ToString(), items, ctx);
    }

    // ---- Scanner ----

    /// <summary>
    /// The script before the caret with comment and string contents blanked (quotes kept, offsets unchanged), the lexical state at the
    /// caret, and where the string the caret is in starts (after its quote).
    /// </summary>
    // NOTE: no regex literals (a quote or slash inside /.../ can confuse it; quote strings end at the line) and template literals are one
    // string (no ${} code). Good enough for completion; a real tokenizer (Acornima's, which Jint ships) if it matters.
    static (char[] Code, Lex State, int StringStart) Scan(string s, int caret)
    {
        var m = s.ToCharArray(0, caret);
        var state = Lex.Code;
        char quote = '\0';
        var stringStart = -1;
        for (var i = 0; i < caret; i++)
        {
            var c = s[i];
            switch (state)
            {
                case Lex.Code:
                    if (c == '/' && i + 1 < caret && s[i + 1] is '/' or '*')
                    {
                        state = s[i + 1] == '/' ? Lex.LineComment : Lex.BlockComment;
                        m[i] = m[i + 1] = ' ';
                        i++;
                    }
                    else if (c is '"' or '\'' or '`')
                    {
                        (state, quote, stringStart) = (c == '`' ? Lex.Template : Lex.String, c, i + 1);
                    }
                    break;
                case Lex.LineComment:
                    if (c == '\n') state = Lex.Code;
                    else m[i] = ' ';
                    break;
                case Lex.BlockComment:
                    m[i] = ' ';
                    if (c == '*' && i + 1 < caret && s[i + 1] == '/')
                    {
                        m[++i] = ' ';
                        state = Lex.Code;
                    }
                    break;
                default:
                    if (c == '\\')
                    {
                        m[i] = ' ';
                        if (i + 1 < caret) m[++i] = ' ';
                    }
                    else if (c == quote) state = Lex.Code;
                    else if (c == '\n' && state == Lex.String) state = Lex.Code; // unterminated: strings don't span lines
                    else if (c is not ('\n' or '\r')) m[i] = ' ';
                    break;
            }
        }
        return (m, state, stringStart);
    }

    /// <summary>The member chain ending just before <paramref name="end"/> (e.g. <c>pm.expect(x).to</c>), or null when there is none.</summary>
    static List<Seg>? Chain(string script, char[] code, int end, out int start)
    {
        List<Seg> segs = [];
        var i = end;
        start = end;
        while (true)
        {
            i = SkipSpaceBack(code, i);
            var call = false;
            while (i > 0 && code[i - 1] is ')' or ']')
            {
                var close = code[i - 1];
                var open = Opening(code, i - 1, close == ')' ? '(' : '[', close);
                if (open < 0) return null;
                if (close == ')') call = true;
                else segs.Add(new(IndexKey(script.AsSpan(open + 1, i - 2 - open)), false, true));
                i = SkipSpaceBack(code, open);
            }
            var j = i;
            while (j > 0 && IsIdent(code[j - 1])) j--;
            if (j == i || char.IsDigit(code[j])) return null;
            segs.Add(new(script[j..i], call, false));
            start = j;
            var k = SkipSpaceBack(code, j);
            if (k == 0 || code[k - 1] != '.') break;
            i = k - 1;
            if (i > 0 && code[i - 1] == '?') i--;
        }
        segs.Reverse();
        return segs;
    }

    /// <summary>Walks <paramref name="chain"/> from a top-level name or a <c>const x = …</c> alias of a chain.</summary>
    static TypeRef? Resolve(string script, char[] code, ReadOnlySpan<Seg> chain, int chainStart, CompletionContext ctx, int depth)
    {
        if (chain.IsEmpty || chain[0].Index) return null;
        TypeRef type;
        if (Find("global", chain[0].Name, ctx) is { } root)
        {
            if (root.IsMethod != chain[0].Call || root.Returns is null) return null;
            type = new(root.Returns);
        }
        else if (depth < 3 && Alias(script, code, chain[0].Name, chainStart, ctx, depth) is { } aliased && !chain[0].Call)
            type = aliased;
        else return null;

        foreach (var seg in chain[1..])
        {
            if (type.Type == "json")
            {
                if (seg.Call) return null;
                var key = seg.Index && seg.Name.Length == 0 ? "[0]" : type.Path.Length == 0 ? seg.Name : "." + seg.Name;
                type = type with { Path = type.Path + key };
                continue;
            }
            if (seg.Index || Find(type.Type, seg.Name, ctx) is not { } member || member.IsMethod != seg.Call || member.Returns is null) return null;
            type = new(member.Returns);
        }
        return type;
    }

    /// <summary>The type of <c>const|let|var name = chain</c>, the last such declaration before <paramref name="before"/>.</summary>
    // NOTE: one-line initializers only, no destructuring or callback parameters (sendRequest's res). Enough for `const json = pm.response.json()`.
    static TypeRef? Alias(string script, char[] code, string name, int before, CompletionContext ctx, int depth)
    {
        ReadOnlySpan<char> m = code.AsSpan(0, before);
        var rhs = -1;
        for (var at = 0; at < m.Length;)
        {
            var i = m[at..].IndexOf(name, StringComparison.Ordinal);
            if (i < 0) break;
            i += at;
            at = i + name.Length;
            if (i > 0 && IsIdent(m[i - 1]) || at < m.Length && IsIdent(m[at])) continue;
            var eq = at;
            while (eq < m.Length && m[eq] is ' ' or '\t') eq++;
            if (eq >= m.Length || m[eq] != '=' || eq + 1 < m.Length && m[eq + 1] is '=' or '>') continue;
            var kw = SkipSpaceBack(code, i);
            if (kw == i || !(EndsWithWord(m[..kw], "const") || EndsWithWord(m[..kw], "let") || EndsWithWord(m[..kw], "var"))) continue;
            rhs = eq + 1;
        }
        if (rhs < 0) return null;
        while (rhs < m.Length && m[rhs] is ' ' or '\t') rhs++;
        var end = rhs;
        while (end < m.Length && m[end] is not (';' or '\n')) end++;
        end = SkipSpaceBack(code, end);
        if (end <= rhs || Chain(script, code, end, out var start) is not { } chain || start != rhs) return null;
        return Resolve(script, code, CollectionsMarshal.AsSpan(chain), start, ctx, depth + 1);
    }

    // ---- Items ----

    static IEnumerable<Member> Members(string type, CompletionContext ctx) =>
        Types.TryGetValue(type, out var members) ? members.Where(m => !m.PostOnly || ctx.Stage == ScriptStage.PostResponse) : [];

    static Member? Find(string type, string name, CompletionContext ctx) => Members(type, ctx).FirstOrDefault(m => m.Name == name);

    /// <param name="callFollows">A "(" already follows the caret: insert the bare name.</param>
    static CompletionItem ToItem(Member m, bool callFollows)
    {
        var kind = m.IsMethod ? CompletionKind.Method : CompletionKind.Property;
        if (!m.IsMethod || callFollows) return new(m.Name, kind, m.Name, m.Name.Length, m.Signature, m.Doc);
        return new(m.Name, kind, m.Name + "()", m.Name.Length + (m.HasArgs ? 1 : 2), m.Signature, m.Doc);
    }

    static CompletionItem ToItem(Snippet s, string indent)
    {
        var raw = s.Body.ReplaceLineEndings("\n");
        var body = raw.Replace("\n", "\n" + indent);
        var caret = body.IndexOf("$0", StringComparison.Ordinal);
        var text = caret < 0 ? body : body.Remove(caret, 2);
        return new(s.Label, CompletionKind.Snippet, text, caret < 0 ? text.Length : caret, raw.Replace("$0", ""), s.Doc);
    }

    /// <summary>Every variable name once, labelled with the scope it resolves from (narrowest wins, like <see cref="VariableContext.Get"/>).</summary>
    static IEnumerable<(string Name, string Scope)> AllVariables(CompletionContext ctx)
    {
        HashSet<string> seen = [];
        foreach (var (names, scope) in new[] { (ctx.Local, "Local"), (ctx.Data, "Data"), (ctx.Environment, "Environment"), (ctx.Collection, "Collection"), (ctx.Globals, "Globals") })
            foreach (var n in names.Order(StringComparer.OrdinalIgnoreCase))
                if (seen.Add(n)) yield return (n, scope);
    }

    static IEnumerable<Candidate> JsonChildren(string path, CompletionContext ctx)
    {
        if (ctx.Stage != ScriptStage.PostResponse || ctx.ResponseJsonPaths is not { } lazy) yield break;
        var head = path.Length == 0 ? "" : path + ".";
        HashSet<string> seen = [];
        foreach (var p in lazy.Value)
        {
            if (p.Length <= head.Length || !p.StartsWith(head, StringComparison.Ordinal)) continue;
            var name = p[head.Length..];
            // NOTE: keys that aren't identifiers need ["key"] access, which a dot completion can't produce; they are left out.
            if (!IsIdentifier(name) || !seen.Add(name)) continue; // also skips deeper paths (they contain . or [)
            yield return new(new(name, CompletionKind.JsonPath, name, name.Length, null, "pm.response.json()." + p), false);
        }
    }

    /// <summary>
    /// Property paths of a JSON document: <c>data</c>, <c>data.items</c>, <c>data.items[0]</c>, <c>data.items[0].id</c>. Arrays contribute
    /// their first element. Capped in count, depth and input size; empty when the body isn't JSON.
    /// </summary>
    public static IReadOnlyList<string> JsonPaths(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > MaxJsonBytes) return [];
        if (utf8.Span.StartsWith("﻿"u8)) utf8 = utf8[3..];
        var trimmed = utf8.Span.TrimStart(" \t\r\n"u8);
        if (trimmed.IsEmpty || trimmed[0] is not ((byte)'{' or (byte)'[')) return [];
        try
        {
            using var doc = JsonDocument.Parse(utf8);
            List<string> paths = [];
            Walk(doc.RootElement, "", paths, 0);
            return paths;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    static void Walk(JsonElement e, string path, List<string> paths, int depth)
    {
        if (depth >= MaxJsonDepth) return;
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                if (paths.Count >= MaxJsonPaths) return;
                var child = path.Length == 0 ? p.Name : path + "." + p.Name;
                paths.Add(child);
                Walk(p.Value, child, paths, depth + 1);
            }
        }
        else if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0 && paths.Count < MaxJsonPaths)
        {
            paths.Add(path + "[0]");
            Walk(e[0], path + "[0]", paths, depth + 1);
        }
    }

    // ---- Ranking ----

    /// <summary>Prefix matches (exact case first), then fuzzy matches by score; ties by recency, stage emphasis, catalogue order.</summary>
    static CompletionResult Rank(int start, string prefix, IEnumerable<Candidate> candidates, CompletionContext ctx)
    {
        Dictionary<string, int> recent = [];
        for (var i = 0; i < ctx.Recent.Count; i++) recent.TryAdd(ctx.Recent[i], i);
        var ranked = new List<(CompletionItem Item, int Class, int Score, int Recent, bool Boost, int Order)>();
        var order = 0;
        foreach (var (item, boost) in candidates)
        {
            int cls, score;
            if (item.Label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                (cls, score) = (2, item.Label.StartsWith(prefix, StringComparison.Ordinal) ? 1 : 0);
            else if ((score = FuzzyMatch.Score(prefix, item.Label)) >= 0) cls = 1;
            else continue;
            ranked.Add((item, cls, score, recent.GetValueOrDefault(item.Label, int.MaxValue), boost, order++));
        }
        ranked.Sort((a, b) =>
            a.Class != b.Class ? b.Class.CompareTo(a.Class)
            : a.Score != b.Score ? b.Score.CompareTo(a.Score)
            : a.Recent != b.Recent ? a.Recent.CompareTo(b.Recent)
            : a.Boost != b.Boost ? b.Boost.CompareTo(a.Boost)
            : a.Order.CompareTo(b.Order));
        return new(start, [.. ranked.Take(MaxItems).Select(r => r.Item)]);
    }

    // ---- Helpers ----

    static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    static bool IsIdentifier(string s) => s.Length > 0 && !char.IsDigit(s[0]) && s.All(IsIdent);

    static int SkipSpaceBack(char[] code, int i)
    {
        while (i > 0 && char.IsWhiteSpace(code[i - 1])) i--;
        return i;
    }

    /// <summary>Index of the bracket opening the one at <paramref name="close"/>, or -1. Strings and comments are already blanked.</summary>
    static int Opening(char[] code, int close, char open, char closer)
    {
        var depth = 0;
        for (var i = close; i >= 0; i--)
        {
            if (code[i] == closer) depth++;
            else if (code[i] == open && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>The key of <c>["key"]</c> / <c>['key']</c>; "" for anything else (an array index).</summary>
    static string IndexKey(ReadOnlySpan<char> inside)
    {
        inside = inside.Trim();
        return inside.Length >= 2 && inside[0] is '"' or '\'' && inside[^1] == inside[0] ? inside[1..^1].ToString() : "";
    }

    static bool EndsWithWord(ReadOnlySpan<char> text, string word) =>
        text.EndsWith(word, StringComparison.Ordinal) && (text.Length == word.Length || !IsIdent(text[^(word.Length + 1)]));

    static string Indent(string script, int at)
    {
        var line = at == 0 ? 0 : script.LastIndexOf('\n', at - 1) + 1;
        var end = line;
        while (end < at && script[end] is ' ' or '\t') end++;
        return script[line..end];
    }
}
