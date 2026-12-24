using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Acornima;
using Acornima.Ast;
using Jint;
using Jint.Runtime;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Sql;
using PostFree.Core.Storage;

namespace PostFree.Core.Scripting;

/// <summary>One <c>pf.sendRequest</c> call, success or failure. <paramref name="ConsoleIndex"/> is the console line count when it finished,
/// so a log can interleave exchanges with console lines; <paramref name="Url"/> is the resolved URL.</summary>
public sealed record ScriptExchange(int ConsoleIndex, string Method, string Url, ResponseData? Response, string? Error, DateTimeOffset At);

/// <summary>Mutable state shared by the scripts of one request run.</summary>
public sealed class ScriptContext(VariableContext vars, RequestItem request)
{
    public VariableContext Vars { get; } = vars;
    /// <summary>The working clone; pre-request scripts mutate it via <c>pf.request</c>.</summary>
    public RequestItem Request { get; } = request;
    /// <summary>Null during pre-request scripts. Replaced when a post-response script changes the response.</summary>
    public ResponseData? Response { get; set; }
    /// <summary>The response as received; set only once a post-response script changed <see cref="Response"/>.</summary>
    public ResponseData? OriginalResponse { get; set; }
    /// <summary>HTML from the last <c>pf.visualizer.set</c>; null if never called or cleared.</summary>
    public string? Visualizer { get; set; }
    public List<TestResult> Tests { get; } = [];
    public List<string> Console { get; } = [];
    /// <summary><c>pf.sendRequest</c> calls in order.</summary>
    public List<ScriptExchange> Exchanges { get; } = [];
    /// <summary>True once a script called setNextRequest; <see cref="NextRequest"/> null then means stop.</summary>
    public bool HasNextRequest { get; set; }
    public string? NextRequest { get; set; }
    /// <summary>A pre-request script called <c>pf.execution.skipRequest()</c>: the request isn't sent.</summary>
    public bool SkipRequest { get; set; }
    /// <summary>Where the last script error happened in the script's own text (1-based); 0 when unknown.</summary>
    public int ErrorLine { get; set; }
    public int ErrorColumn { get; set; }
    /// <summary>Set by <see cref="RequestRunner"/>: the step whose error stopped the run.</summary>
    public ScriptErrorLocation? ErrorAt { get; set; }
}

/// <summary>Runs one script in a fresh sandboxed Jint engine (no CLR access) exposing the <c>pf</c> scripting API.
/// Limits and capabilities come from <see cref="HttpEngine.ScriptOptions"/>; an explicit <paramref name="timeout"/> wins over its TimeoutMs.</summary>
public sealed partial class ScriptEngine(HttpEngine http, TimeSpan? timeout = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    const int MaxCachedScripts = 500;

    /// <summary>Parsed on first run, not at type load (keeps app startup free of Jint parsing).</summary>
    static readonly Lazy<Prepared<Script>> Prelude = new(() => Engine.PrepareScript(PreludeJs, "prelude"));
    /// <summary>Parsed user scripts by strictness and source text. Prepared scripts are immutable and shareable across engines.</summary>
    static readonly ConcurrentDictionary<(bool Strict, string Script), (Prepared<Script> Code, bool Async)> Parsed = new();

    static (Prepared<Script> Code, bool Async) Prepare(string script, bool strict)
    {
        if (Parsed.TryGetValue((strict, script), out var prepared)) return prepared;
        // NOTE: crude bound: clears the whole cache when full instead of evicting LRU. Fine below ~500 distinct scripts.
        if (Parsed.Count >= MaxCachedScripts) Parsed.Clear();
        return Parsed[(strict, script)] = Parse(script, strict);
    }

    /// <summary>What a script using top-level <c>await</c> runs in: on the first line, so line numbers stay the user's.</summary>
    const string AsyncHead = "(async () => {";

    /// <summary>The script as written, or, when only a top-level <c>await</c> keeps it from parsing, inside an async function.</summary>
    static (Prepared<Script> Code, bool Async) Parse(string script, bool strict)
    {
        try { return (Engine.PrepareScript(script, "script", strict), false); }
        catch (Exception e) when ((e.InnerException as ParseErrorException ?? e as ParseErrorException) is not null && AwaitWord().IsMatch(script))
        {
            try { return (Engine.PrepareScript(AsyncHead + script + "\n})()", "script", strict), true); }
            catch (Exception inner) when ((inner.InnerException as ParseErrorException ?? inner as ParseErrorException) is { } p)
            {
                // A real mistake: reported where the user made it (one past the end, such as a missing brace, on the last line).
                var lines = script.Split('\n');
                if (p.LineNumber > lines.Length) throw;
                throw new AwaitScriptException(p.LineNumber, (p.LineNumber == 1 ? Math.Max(0, p.Column - AsyncHead.Length) : p.Column) + 1, p.Description);
            }
        }
    }

    sealed class AwaitScriptException(int line, int column, string message) : Exception(message)
    {
        public int Line => line;
        public int Column => column;
    }

    [GeneratedRegex(@"\bawait\b")]
    private static partial Regex AwaitWord();

    /// <returns>Null on success, else the error message. Tests/console/request changes up to the error are kept in <paramref name="ctx"/>.</returns>
    public string? Run(string? script, ScriptContext ctx, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(script)) return null;
        var so = http.ScriptOptions;
        // 0 (or less) = no limit, as for HttpOptions.TimeoutMs; cancellation still stops the script.
        var limit = timeout ?? (so.TimeoutMs > 0 ? TimeSpan.FromMilliseconds(so.TimeoutMs) : Timeout.InfiniteTimeSpan);
        var engine = new Engine(o =>
        {
            o.CancellationToken(ct).CatchClrExceptions().Strict(so.StrictMode);
            if (limit > TimeSpan.Zero) o.TimeoutInterval(limit);
            if (so.MemoryMb > 0) o.LimitMemory(so.MemoryMb * 1_000_000L);
            if (so.RecursionLimit > 0) o.LimitRecursion(so.RecursionLimit);
        });
        var vars = ctx.Vars;
        var clock = Stopwatch.StartNew();
        var cut = false; // a sleep ran into the script timeout

        engine.SetValue("__pf_get", new Func<string, string, string?>((scope, key) =>
            scope == "variables" ? vars.Get(key) : Scope(vars, scope).GetValueOrDefault(key)));
        engine.SetValue("__pf_set", new Action<string, string, string>((scope, key, value) =>
        {
            Scope(vars, scope)[key] = value;
            vars.ScriptWritten.Add(key);
        }));
        engine.SetValue("__pf_unset", new Action<string, string>((scope, key) =>
        {
            Scope(vars, scope).Remove(key);
            vars.ScriptWritten.Add(key); // another scope's value shows through now
        }));
        engine.SetValue("__pf_clear", new Action<string>(scope =>
        {
            var values = Scope(vars, scope);
            vars.ScriptWritten.UnionWith(values.Keys);
            values.Clear();
        }));
        engine.SetValue("__pf_all", new Func<string, string>(scope => JsonSerializer.Serialize(scope == "variables" ? Merged(vars) : Scope(vars, scope))));
        engine.SetValue("__pf_resolve", new Func<string, string>(vars.Resolve));
        engine.SetValue("__pf_log", new Action<string, string>((level, text) => ctx.Console.Add(level == "log" ? text : $"[{level}] {text}")));
        engine.SetValue("__pf_test", new Action<string, bool, string?>((name, passed, error) => ctx.Tests.Add(new TestResult(name, passed, error))));
        engine.SetValue("__pf_next", new Action<string?>(name => (ctx.HasNextRequest, ctx.NextRequest) = (true, name)));
        engine.SetValue("__pf_skip", new Action(() =>
        {
            if (ctx.Response is not null) throw new InvalidOperationException("pf.execution.skipRequest() works in pre-request scripts only.");
            ctx.SkipRequest = true;
        }));
        engine.SetValue("__pf_info", new Func<string>(() => JsonSerializer.Serialize(new
        {
            eventName = ctx.Response is null ? "prerequest" : "test",
            iteration = vars.Iteration,
            iterationCount = vars.IterationCount,
            requestName = ctx.Request.Name,
            requestId = ctx.Request.Id.ToString(),
        })));
        engine.SetValue("__pf_envname", vars.EnvironmentName);
        engine.SetValue("__pf_send", so.AllowSendRequest
            ? new Func<string, string>(json => Send(json, ctx, ct))
            : new Func<string, string>(_ => throw new InvalidOperationException("pf.sendRequest is disabled in Preferences → Scripting.")));
        engine.SetValue("__pf_run", so.AllowSendRequest
            ? new Func<string, string>(target => RunSaved(target, ctx, ct))
            : new Func<string, string>(_ => throw new InvalidOperationException("pf.execution.runRequest is disabled in Preferences → Scripting.")));
        engine.SetValue("__pf_sleep", new Action<double>(ms =>
        {
            if (!(ms > 0)) return;
            var left = limit > TimeSpan.Zero ? (limit - clock.Elapsed).TotalMilliseconds : int.MaxValue;
            cut |= ms >= left;
            ct.WaitHandle.WaitOne((int)Math.Clamp(ms, 0, Math.Clamp(left, 0, int.MaxValue)));
            ct.ThrowIfCancellationRequested();
        }));
        engine.SetValue("__pf_cookies", new Func<string>(() => JsonSerializer.Serialize(
            CookieUri(ctx) is { } uri ? http.Cookies.GetCookies(uri).Select(c => new KeyValue { Key = c.Name, Value = c.Value }) : [], WorkspaceStore.Json)));
        engine.SetValue("__pf_cookie_set", new Action<string, string?>((name, value) =>
        {
            var uri = CookieUri(ctx) ?? throw new InvalidOperationException("pf.cookies: the request has no valid URL yet.");
            if (value is not null) http.Cookies.Add(uri, new Cookie(name, value, "/"));
            else
                foreach (var c in http.Cookies.GetCookies(uri).Where(c => c.Name == name)) c.Expired = true;
        }));
        engine.SetValue("__pf_sql", new Func<string, string, string?, string>((name, sql, args) => Sql(name, sql, args, vars, limit, ct)));
        engine.SetValue("btoa", new Func<string, string>(s => Convert.ToBase64String(Encoding.Latin1.GetBytes(s))));
        engine.SetValue("atob", new Func<string, string>(s => Encoding.Latin1.GetString(Convert.FromBase64String(s))));
        engine.SetValue("__pf_vis", new Action<string?>(html => ctx.Visualizer = html));
        engine.SetValue("__pf_reason", new Func<int, string>(Reason));
        // Serialized only when the script reads pf.request (its body and auth: only when read) / pf.response.
        engine.SetValue("__pf_request", new Func<string>(() => JsonSerializer.Serialize(new RequestDto(ctx.Request.Url, ctx.Request.Method, ctx.Request.Headers, null, null), WorkspaceStore.Json)));
        engine.SetValue("__pf_body", new Func<string>(() => JsonSerializer.Serialize(ToDto(ctx.Request.Body), WorkspaceStore.Json)));
        engine.SetValue("__pf_auth", new Func<string>(() => JsonSerializer.Serialize(ToDto(ctx.Request.EffectiveAuth()), WorkspaceStore.Json)));
        engine.SetValue("__pf_response", new Func<string>(() => ctx.Response is null ? "null" : JsonSerializer.Serialize(ToDto(ctx.Response), WorkspaceStore.Json)));

        var wrapped = false;
        try
        {
            engine.Execute(Prelude.Value);
            if (ScriptLibraries.Mentioned(script)) ScriptLibraries.Install(engine, http.WorkspaceRoot);
            (var code, wrapped) = Prepare(script, so.StrictMode);
            var result = engine.Evaluate(code);
            // setTimeout callbacks, each followed by what awaited it. Every Invoke restarts the engine's own timeout, hence the clock.
            while (!cut && engine.Invoke("__pf_tick").AsBoolean())
            {
                engine.Advanced.ProcessTasks();
                cut |= limit > TimeSpan.Zero && clock.Elapsed > limit;
            }
            if (cut) throw new TimeoutException();
            if (wrapped) result.UnwrapIfPromise(TimeSpan.FromMilliseconds(1)); // nothing is left to run: settled, or it never will be
            // Null unless the script touched pf.request or changed pf.response: no cost otherwise.
            if (engine.Invoke("__pf_export") is var exported && exported.IsString()) Apply(ctx, exported.AsString(), Files(vars, "pf.request.body"));
            return null;
        }
        catch (TimeoutException)
        {
            return $"Script timed out after {limit.TotalSeconds:0.###}s.";
        }
        catch (Exception ex)
        {
            // Any failure of user code (JS throw, parse error, limits, cancellation) is a script error, not a crash.
            (ctx.ErrorLine, ctx.ErrorColumn) = Where(ex);
            if (wrapped && ctx.ErrorLine == 1) ctx.ErrorColumn = Math.Max(1, ctx.ErrorColumn - AsyncHead.Length);
            return ctx.ErrorLine > 0 ? $"Line {ctx.ErrorLine}: {Message(ex)}" : Message(ex);
        }
    }

    /// <summary>The line and column in the user's script where <paramref name="ex"/> happened: a syntax error's position, a throw's own
    /// location, or (a throw inside the pf API, such as a failed assertion) the script's line that called it. (0, 0) when unknown.</summary>
    static (int Line, int Column) Where(Exception ex)
    {
        switch (ex.InnerException as ParseErrorException ?? ex) // PrepareScript wraps the parser's error
        {
            case AwaitScriptException a:
                return (a.Line, a.Column);
            case PromiseRejectedException p when p.RejectedValue.IsObject() && ScriptFrame().Match(p.RejectedValue.AsObject().Get("stack").ToString()) is { Success: true } at:
                return (int.Parse(at.Groups[1].ValueSpan, CultureInfo.InvariantCulture), int.Parse(at.Groups[2].ValueSpan, CultureInfo.InvariantCulture));
            case ParseErrorException p:
                return (p.LineNumber, p.Column + 1);
            case JavaScriptException js:
                if (js.Location.SourceFile == "script") return (js.Location.Start.Line, js.Location.Start.Column + 1);
                if (js.JavaScriptStackTrace is { } stack && ScriptFrame().Match(stack) is { Success: true } m)
                    return (int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].ValueSpan, CultureInfo.InvariantCulture));
                return (0, 0);
            default:
                return (0, 0);
        }
    }

    /// <summary>A syntax error's description without the position Acornima appends (the line is reported separately).</summary>
    static string Message(Exception ex) => ex is PromiseRejectedException r
        ? r.RejectedValue.IsObject() ? r.RejectedValue.AsObject().Get("message").ToString()
            : r.RejectedValue.ToString() is var text && text.StartsWith("Timeout of ", StringComparison.Ordinal) ? "The script awaits something that never finishes." : text
        : (ex.InnerException as ParseErrorException ?? ex as ParseErrorException) is { } p ? p.Description : ex.Message;

    [GeneratedRegex(@"\bscript:(\d+):(\d+)")]
    private static partial Regex ScriptFrame();

    /// <summary>
    /// The first syntax error of <paramref name="script"/>, or null when it parses. Parsing only (no engine, nothing runs): cheap
    /// enough to call while typing, from any thread.
    /// </summary>
    public static (int Line, int Column, string Message)? SyntaxError(string script, bool strict = false)
    {
        try
        {
            Parse(script, strict); // the parser and options a run uses
            return null;
        }
        catch (AwaitScriptException e) { return (e.Line, e.Column, e.Message); }
        catch (Exception e) when ((e.InnerException as ParseErrorException ?? e as ParseErrorException) is { } p)
        {
            return (p.LineNumber, p.Column + 1, p.Description);
        }
    }

    static Dictionary<string, string> Scope(VariableContext v, string scope) => scope switch
    {
        "environment" => v.Environment,
        "collectionVariables" => v.Collection,
        "globals" => v.Globals,
        "iterationData" => v.Data,
        _ => v.Local,
    };

    static Dictionary<string, string> Merged(VariableContext v)
    {
        Dictionary<string, string> all = [];
        foreach (var scope in new[] { v.Globals, v.Collection, v.Environment, v.Data, v.Local })
            foreach (var (k, val) in scope) all[k] = val;
        return all;
    }

    /// <summary>Checks a script's file path (<see cref="ScriptFiles"/>); a refused one throws, failing the script.</summary>
    Func<string, string> Files(VariableContext vars, string api) =>
        src => ScriptFiles.Resolve(vars.Resolve(src), http.WorkspaceRoot, http.ScriptOptions.AllowFilesOutsideWorkspace, api);

    string Send(string json, ScriptContext ctx, CancellationToken ct)
    {
        var vars = ctx.Vars;
        var spec = JsonSerializer.Deserialize<SendDto>(json, WorkspaceStore.Json)!;
        int? timeoutMs = spec.Timeout is > 0 and var t ? (int)Math.Min(t, int.MaxValue) : null;
        var req = new RequestItem
        {
            Url = spec.Url,
            Method = string.IsNullOrEmpty(spec.Method) ? "GET" : spec.Method,
            Headers = spec.Headers ?? [],
            Auth = spec.Auth is null ? new() : ToAuth(spec.Auth),
            Settings = timeoutMs is null ? null : new() { TimeoutMs = timeoutMs },
        };
        if (spec.Body is { } b)
        {
            // Built before the send's try: a refused file fails the script rather than reaching the callback as a request error.
            var files = Files(vars, "pf.sendRequest");
            req.Body.Mode = ParseMode(b.Mode) ?? BodyMode.Raw;
            req.Body.Raw = b.Raw;
            req.Body.GraphQLVariables = b.Variables;
            req.Body.Form = ToForm(b.Form, [], files);
            if (b.File is not null) req.Body.FilePath = files(b.File);
        }
        try
        {
            // NOTE: sync over async inside the Jint callback (Jint scripts are synchronous). Task.Run dodges UI
            // sync-context deadlocks; time spent here counts toward the script timeout. Go async via Jint promises if it matters.
            var res = Task.Run(() => http.SendAsync(req, vars, ct), ct).GetAwaiter().GetResult();
            ctx.Exchanges.Add(new(ctx.Console.Count, res.SentMethod ?? req.Method, res.RequestUrl ?? vars.Resolve(req.Url), res, null, DateTimeOffset.Now));
            return JsonSerializer.Serialize(new { response = ToDto(res) }, WorkspaceStore.Json);
        }
        catch (HttpRequestException ex) when (ex.InnerException is TimeoutException && timeoutMs is not null)
        {
            return Failed($"pf.sendRequest timed out after {timeoutMs} ms.");
        }
        catch (Exception ex)
        {
            return Failed(ex.Message);
        }

        string Failed(string error)
        {
            ctx.Exchanges.Add(new(ctx.Console.Count, req.Method, vars.Resolve(req.Url), null, error, DateTimeOffset.Now));
            return JsonSerializer.Serialize(new { error });
        }
    }

    /// <summary>The URL whose cookies <c>pf.cookies</c> reads and changes: the one sent, or before the send the request's as saved.</summary>
    // NOTE: a script's own change to pf.request.url counts from the next script on (it is applied when the script ends).
    static Uri? CookieUri(ScriptContext ctx)
    {
        var url = ctx.Response?.RequestUrl ?? ctx.Vars.Resolve(ctx.Request.UrlWithPathVariables()).Trim();
        return Uri.TryCreate(url.Contains("://", StringComparison.Ordinal) ? url : "http://" + url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;
    }

    /// <summary>How deep <c>pf.execution.runRequest</c> calls nest (a request whose script runs itself would never end).</summary>
    const int MaxNestedRuns = 5;
    static readonly AsyncLocal<int> Nested = new();

    /// <summary>
    /// <c>pf.execution.runRequest</c>: a saved request of the same collection, by id or name, with its auth and all its scripts, on the
    /// same variables. Its console lines and exchanges join this run's; its tests don't. <c>{ response: null }</c> when it skipped itself.
    /// </summary>
    string RunSaved(string target, ScriptContext ctx, CancellationToken ct)
    {
        var found = (ctx.Request.Parent is { } parent ? CollectionRunner.Order(parent.Collection) : []).Where(r => r.Id.ToString().Equals(target, StringComparison.OrdinalIgnoreCase) || r.Name == target).ToList();
        if (found.Count == 0) throw new InvalidOperationException($"pf.execution.runRequest: no request \"{target}\" in this collection.");
        if (found.Count > 1) throw new InvalidOperationException($"pf.execution.runRequest: {found.Count} requests are named \"{target}\"; use the request's id.");
        if (Nested.Value >= MaxNestedRuns) throw new InvalidOperationException($"pf.execution.runRequest: more than {MaxNestedRuns} requests deep; does a request run itself?");
        var request = found[0];
        var named = ctx.Vars.TakeNamed(); // the run starts its own {{$… as name}} values
        Nested.Value++;
        try
        {
            // NOTE: sync over async, as Send; the whole run counts toward this script's timeout.
            var run = Task.Run(() => new RequestRunner(http, this).RunAsync(request, ctx.Vars, ct), ct).GetAwaiter().GetResult();
            var at = ctx.Console.Count;
            ctx.Exchanges.AddRange(run.Exchanges.Select(x => x with { ConsoleIndex = at + x.ConsoleIndex }));
            if (run.Response is { } sent)
                ctx.Exchanges.Insert(ctx.Exchanges.Count - run.Exchanges.Count(x => x.ConsoleIndex > run.PreRequestConsoleCount),
                    new(at + run.PreRequestConsoleCount, sent.SentMethod ?? request.Method, sent.RequestUrl ?? ctx.Vars.Resolve(request.Url), sent, null, DateTimeOffset.Now));
            ctx.Console.AddRange(run.Console.Select(l => $"[{request.Name}] {l}"));
            return run.Error is { } error && !run.Skipped
                ? JsonSerializer.Serialize(new { error = $"{request.Name}: {error}" })
                : JsonSerializer.Serialize(new { response = run.Response is { } res ? ToDto(res) : null }, WorkspaceStore.Json);
        }
        finally
        {
            Nested.Value--;
            ctx.Vars.TakeNamed(named);
        }
    }

    /// <summary>
    /// <c>pf.sql.query</c>: one read-only statement against a workspace connection (<see cref="SqlScript"/>), at most
    /// <see cref="SqlScript.MaxRows"/> rows. Sync over async like <see cref="Send"/>; the wait is bounded by what is left of the script
    /// timeout, so a slow query can't hold the script past it.
    /// </summary>
    string Sql(string name, string sql, string? args, VariableContext vars, TimeSpan limit, CancellationToken ct)
    {
        if (http.SqlConnections is not { } connections) throw new InvalidOperationException("pf.sql.query is not available here (no workspace connections).");
        var target = connections(name, vars.Resolve) ?? throw new InvalidOperationException($"pf.sql.query: no database connection named \"{name}\".");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (limit > TimeSpan.Zero) cts.CancelAfter(limit);
        try { return Task.Run(() => SqlScript.QueryAsync(target, sql, SqlScript.Args(args), SqlScript.MaxRows, cts.Token), cts.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"pf.sql.query timed out after {limit.TotalSeconds:0.###}s (the script timeout).");
        }
    }

    /// <summary>The standard reason phrase of <paramref name="code"/>; "" for an unknown code.</summary>
    static string Reason(int code)
    {
        using var m = new HttpResponseMessage((System.Net.HttpStatusCode)code);
        return m.ReasonPhrase ?? "";
    }

    static ResponseDto ToDto(ResponseData r) => new(r.StatusCode, r.ReasonPhrase,
        [.. r.Headers.Select(h => new KeyValue { Key = h.Key, Value = h.Value })], r.BodyText,
        (long)r.Elapsed.TotalMilliseconds, r.Body.Length);

    // Postman's names (urlencoded, formdata, file); the model's own names are read too.
    static string ModeName(BodyMode m) => m switch
    {
        BodyMode.Raw => "raw", BodyMode.Json => "json", BodyMode.FormUrlEncoded => "urlencoded", BodyMode.FormData => "formdata",
        BodyMode.Binary => "file", BodyMode.GraphQL => "graphql", _ => "none",
    };

    static BodyMode? ParseMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        "none" => BodyMode.None, "raw" => BodyMode.Raw, "json" => BodyMode.Json, "urlencoded" or "formurlencoded" => BodyMode.FormUrlEncoded,
        "formdata" => BodyMode.FormData, "file" or "binary" => BodyMode.Binary, "graphql" => BodyMode.GraphQL, _ => null,
    };

    static string AuthName(AuthType t) => t switch
    {
        AuthType.Basic => "basic", AuthType.Bearer => "bearer", AuthType.ApiKey => "apikey", AuthType.Digest => "digest",
        AuthType.Ntlm => "ntlm", AuthType.OAuth2 => "oauth2", _ => "noauth",
    };

    static AuthConfig ToAuth(AuthDto a)
    {
        var type = a.Type?.ToLowerInvariant() switch
        {
            "basic" => AuthType.Basic, "bearer" => AuthType.Bearer, "apikey" => AuthType.ApiKey, "digest" => AuthType.Digest,
            "ntlm" => AuthType.Ntlm, "oauth2" => AuthType.OAuth2, "inherit" => AuthType.Inherit, _ => AuthType.None,
        };
        Dictionary<string, string> values = [];
        if (type is not (AuthType.None or AuthType.Inherit))
            foreach (var kv in a.Values ?? []) if (kv.Key.Length > 0) values[kv.Key] = kv.Value;
        return new AuthConfig { Type = type, Values = values };
    }

    /// <summary>Text parts as the script left them. A file part the script kept (found by its index, src unchanged) stays as the user
    /// set it; a new or re-pointed one goes through <paramref name="file"/>, which refuses paths a script may not read.</summary>
    static List<KeyValue> ToForm(List<FormDto>? form, List<KeyValue> original, Func<string, string> file)
    {
        List<KeyValue> list = [];
        foreach (var f in form ?? [])
        {
            if (f.File is { } i && i >= 0 && i < original.Count && original[i].IsFile && (f.Src is null || f.Src == original[i].Value))
                list.Add(original[i]);
            else if (f.Type == "file")
                list.Add(new KeyValue { Key = f.Key ?? "", Value = file(f.Src ?? ""), IsFile = true, Enabled = f.Enabled, ContentType = f.ContentType, Description = f.Description });
            else
                list.Add(new KeyValue { Key = f.Key ?? "", Value = f.Value ?? "", Enabled = f.Enabled, ContentType = f.ContentType, Description = f.Description });
        }
        return list;
    }

    static BodyDto ToDto(RequestBody b) => new(ModeName(b.Mode), b.Raw,
        [.. b.Form.Select((f, i) => f.IsFile
            ? new FormDto(f.Key, f.Value, f.Enabled, "file", f.ContentType, f.Description, i, f.Value)
            : new FormDto(f.Key, f.Value, f.Enabled, "text", f.ContentType, f.Description))],
        b.GraphQLVariables, b.FilePath);

    static AuthDto ToDto(AuthConfig a) => new(AuthName(a.Type), [.. a.Values.Select(kv => new KeyValue { Key = kv.Key, Value = kv.Value })]);

    static void Apply(ScriptContext ctx, string json, Func<string, string> file)
    {
        var dto = JsonSerializer.Deserialize<ExportDto>(json, WorkspaceStore.Json)!;
        if (dto.Request is { } q)
        {
            var r = ctx.Request;
            r.Url = q.Url;
            r.Method = q.Method;
            r.Headers = q.Headers ?? [];
            if (q.Body is { } b) // null when the script never read pf.request.body
            {
                if (ParseMode(b.Mode) is { } mode) r.Body.Mode = mode;
                r.Body.Raw = b.Raw;
                r.Body.GraphQLVariables = b.Variables;
                r.Body.Form = ToForm(b.Form, r.Body.Form, file);
                if (b.File != r.Body.FilePath) r.Body.FilePath = b.File is null ? null : file(b.File); // unchanged: kept as the user set it
            }
            if (q.Auth is not null) r.Auth = ToAuth(q.Auth); // null unless changed, so an inherited auth stays inherited
        }
        if (dto.Response is { } s && ctx.Response is { } res)
        {
            List<KeyValuePair<string, string>> headers = [.. (s.Headers ?? []).Where(h => h.Enabled && h.Key.Length > 0).Select(h => KeyValuePair.Create(h.Key, h.Value))];
            var body = s.Body is null ? res.Body : Encoding.UTF8.GetBytes(s.Body); // headers or status only: the bytes stay as received
            if (s.Body is not null)
                for (var i = 0; i < headers.Count; i++)
                    if (headers[i].Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        headers[i] = KeyValuePair.Create(headers[i].Key, body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            ctx.OriginalResponse ??= res;
            ctx.Response = res with
            {
                StatusCode = s.Code,
                ReasonPhrase = s.Status ?? "",
                Headers = headers,
                Body = body,
                ContentType = headers.FirstOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value,
            };
        }
    }

    sealed record ExportDto(RequestDto? Request, ResponseOut? Response);
    sealed record RequestDto(string Url, string Method, List<KeyValue>? Headers, BodyDto? Body, AuthDto? Auth);
    /// <param name="File">The file body's path (Postman's file.src).</param>
    sealed record BodyDto(string? Mode, string? Raw, List<FormDto>? Form, string? Variables, string? File = null);
    /// <param name="File">A file part's index in the model's form list.</param>
    /// <param name="Src">A file part's path.</param>
    sealed record FormDto(string? Key, string? Value, bool Enabled = true, string? Type = null, string? ContentType = null, string? Description = null,
        int? File = null, string? Src = null);
    sealed record AuthDto(string? Type, List<KeyValue>? Values);
    sealed record SendDto(string Url, string? Method, List<KeyValue>? Headers, BodyDto? Body, AuthDto? Auth, double? Timeout);
    sealed record ResponseDto(int Code, string Status, List<KeyValue> Headers, string Body, long ResponseTime, int ResponseSize);
    /// <param name="Body">Null when only the status or headers changed.</param>
    sealed record ResponseOut(int Code, string? Status, List<KeyValue>? Headers, string? Body);

    const string PreludeJs = """
        (() => {
          const fmt = v => {
            if (typeof v === 'string') return "'" + v + "'";
            if (v === undefined) return 'undefined';
            if (typeof v === 'function') return '[Function]';
            if (v instanceof RegExp) return String(v);
            try { return JSON.stringify(v); } catch (e) { return String(v); }
          };
          const str = v => v === undefined || v === null ? '' : typeof v === 'string' ? v : typeof v === 'object' ? JSON.stringify(v) : String(v);
          const show = v => typeof v === 'string' ? v : v === undefined ? 'undefined' : fmt(v);
          const typeOf = v => v === null ? 'null' : Array.isArray(v) ? 'array' : v instanceof RegExp ? 'regexp' : typeof v;
          const deepEq = (a, b) => {
            if (a === b) return true;
            if (typeof a !== 'object' || typeof b !== 'object' || a === null || b === null) return a !== a && b !== b;
            if (Array.isArray(a) !== Array.isArray(b)) return false;
            const ka = Object.keys(a), kb = Object.keys(b);
            return ka.length === kb.length && ka.every(k => Object.prototype.hasOwnProperty.call(b, k) && deepEq(a[k], b[k]));
          };

          // A property path such as data.items[0].id (a leading $. is allowed).
          const at = (o, p) => {
            for (const part of String(p).replace(/^\$\.?/, '').match(/[^.[\]]+|\[\d+\]/g) || []) {
              const k = part[0] === '[' ? Number(part.slice(1, -1)) : part;
              if (o === null || typeof o !== 'object' || !(k in o)) return { found: false };
              o = o[k];
            }
            return { found: true, v: o };
          };

          class AssertionError extends Error { constructor(m) { super(m); this.name = 'AssertionError'; } }

          // Built on first pf.expect: ~40% of the prelude's cost, and most pre-request scripts never assert.
          let assertionClass;
          const defineAssertion = () => {
          class Assertion {
            constructor(obj) { this._obj = obj; this._not = false; this._deep = false; }
            _assert(ok, msg) {
              if (!!ok !== this._not) return this;
              const shown = fmt(this._obj); // a whole response body would bury the message
              throw new AssertionError('expected ' + (shown.length > 120 ? shown.slice(0, 117) + '...' : shown) + ' to ' + (this._not ? 'not ' : '') + msg);
            }
            get not() { this._not = !this._not; return this; }
            // As in Chai: .deep.equal compares like .eql.
            get deep() { this._deep = true; return this; }
            equal(v) { return this._deep ? this.eql(v) : this._assert(this._obj === v, 'equal ' + fmt(v)); }
            eql(v) { return this._assert(deepEq(this._obj, v), 'deeply equal ' + fmt(v)); }
            get true() { return this._assert(this._obj === true, 'be true'); }
            get false() { return this._assert(this._obj === false, 'be false'); }
            get null() { return this._assert(this._obj === null, 'be null'); }
            get undefined() { return this._assert(this._obj === undefined, 'be undefined'); }
            get ok() { return this._assert(this._obj, 'be truthy'); }
            get exist() { return this._assert(this._obj != null, 'exist'); }
            get empty() {
              const o = this._obj;
              return this._assert(o != null && (typeof o === 'string' || Array.isArray(o) ? o.length === 0 : Object.keys(o).length === 0), 'be empty');
            }
            above(n) { return this._assert(this._obj > n, 'be above ' + n); }
            below(n) { return this._assert(this._obj < n, 'be below ' + n); }
            least(n) { return this._assert(this._obj >= n, 'be at least ' + n); }
            most(n) { return this._assert(this._obj <= n, 'be at most ' + n); }
            _include(v) {
              const o = this._obj;
              const ok = typeof o === 'string' ? o.includes(v)
                : Array.isArray(o) ? o.some(x => deepEq(x, v))
                : o !== null && typeof o === 'object' && v !== null && typeof v === 'object' ? Object.keys(v).every(k => deepEq(o[k], v[k]))
                : false;
              return this._assert(ok, 'include ' + fmt(v));
            }
            get any() { this._any = true; return this; }
            get all() { this._any = false; return this; }
            // Exactly these keys; after .include / .contain at least these; after .any at least one of them.
            keys(...k) {
              if (k.length === 1 && k[0] !== null && typeof k[0] === 'object') k = Array.isArray(k[0]) ? k[0] : Object.keys(k[0]);
              k = k.map(String);
              const o = this._obj, own = o !== null && typeof o === 'object' ? Object.keys(o) : [];
              const found = k.filter(x => own.includes(x)).length;
              const ok = this._any ? found > 0 : found === k.length && (this._contains || own.length === k.length);
              return this._assert(ok, 'have ' + (this._any ? 'any of' : this._contains ? 'at least' : 'exactly') + ' the keys ' + k.map(fmt).join(', '));
            }
            oneOf(list) {
              return this._assert(Array.isArray(list) && list.some(x => this._deep ? deepEq(x, this._obj) : x === this._obj), 'be one of ' + fmt(list));
            }
            within(lo, hi) { return this._assert(this._obj >= lo && this._obj <= hi, 'be within ' + lo + '..' + hi); }
            // The same members in any order (compared deeply); after .include / .contain, a superset of them.
            members(list) {
              const o = this._obj, has = (a, x) => a.some(y => deepEq(x, y));
              const ok = Array.isArray(o) && Array.isArray(list) && list.every(x => has(o, x))
                && (this._contains || o.length === list.length && o.every(y => has(list, y)));
              return this._assert(ok, (this._contains ? 'include' : 'have the same') + ' members as ' + fmt(list));
            }
            instanceOf(c) { return this._assert(typeof c === 'function' && this._obj instanceof c, 'be an instance of ' + (c && c.name || fmt(c))); }
            jsonSchema(schema) {
              const errors = validate(this._obj, schema);
              return this._assert(errors.length === 0, 'match the JSON schema' + (errors.length ? ' (' + errors.slice(0, 5).join('; ') + ')' : ''));
            }
            property(name, ...val) {
              const o = this._obj;
              const hit = this._nested ? at(o, name) : { found: o !== null && o !== undefined && name in Object(o) };
              const has = hit.found, v = this._nested ? hit.v : has ? o[name] : undefined;
              if (val.length) this._assert(has && deepEq(v, val[0]), 'have property ' + fmt(name) + ' of ' + fmt(val[0]));
              else this._assert(has, 'have property ' + fmt(name));
              return this._not ? this : new Assertion(v);
            }
            // As in Chai: .nested.property('a.b[0].c').
            get nested() { this._nested = true; return this; }
            closeTo(n, delta) { return this._assert(Math.abs(this._obj - n) <= delta, 'be within ' + delta + ' of ' + n); }
            satisfy(fn) { return this._assert(fn(this._obj), 'satisfy ' + fn); }
            startWith(s) { return this._assert(typeof this._obj === 'string' && this._obj.startsWith(s), 'start with ' + fmt(s)); }
            endWith(s) { return this._assert(typeof this._obj === 'string' && this._obj.endsWith(s), 'end with ' + fmt(s)); }
            get NaN() { return this._assert(Number.isNaN(this._obj), 'be NaN'); }
            get finite() { return this._assert(Number.isFinite(this._obj), 'be a finite number'); }
            // expect(fn).to.throw(): anything, an error class, or a message (text it contains, or a pattern).
            throw(want) {
              let threw = false, err;
              try { this._obj(); } catch (e) { threw = true; err = e; }
              const text = String(err && err.message !== undefined ? err.message : err);
              const ok = threw && (want === undefined || (typeof want === 'function' ? err instanceof want : want instanceof RegExp ? want.test(text) : text.includes(want)));
              return this._assert(ok, 'throw' + (want === undefined ? '' : ' ' + (typeof want === 'function' ? want.name : fmt(want))) + (threw ? ' (threw ' + fmt(text) + ')' : ''));
            }
            lengthOf(n) {
              const o = this._obj, l = o == null ? undefined : o.length !== undefined ? o.length : o.size;
              return this._assert(l === n, 'have length ' + n + ' (got ' + l + ')');
            }
            match(re) { return this._assert(re.test(String(this._obj)), 'match ' + re); }
            _a(type) { return this._assert(typeOf(this._obj) === String(type).toLowerCase(), 'be a ' + type); }
          }
          const P = Assertion.prototype;
          for (const [alias, target] of [['equals', 'equal'], ['eq', 'equal'], ['eqls', 'eql'], ['gt', 'above'],
            ['greaterThan', 'above'], ['lt', 'below'], ['lessThan', 'below'], ['gte', 'least'], ['lte', 'most'], ['matches', 'match'],
            ['key', 'keys'], ['instanceof', 'instanceOf'], ['approximately', 'closeTo'], ['throws', 'throw'], ['Throw', 'throw'], ['length', 'lengthOf'],
            ['string', '_include'], ['ownProperty', 'property']])
            P[alias] = P[target];
          for (const w of ['to', 'be', 'been', 'is', 'that', 'which', 'and', 'has', 'have', 'with', 'at', 'of', 'same', 'does'])
            Object.defineProperty(P, w, { get() { return this; } });
          // As in Chai, include is a chainable method: called, it asserts; read as a word (.include.keys, .contain.members), it makes
          // the next keys / members check a subset one. The function stands in for the assertion (its prototype), so the chain goes on.
          // a / an chain the same way (.to.be.an.instanceOf(Date)) without the flag.
          const chainable = (method, contains) => ({
            get() {
              const f = v => this[method](v);
              Object.setPrototypeOf(f, this);
              if (contains) f._contains = true;
              return f;
            },
          });
          for (const w of ['include', 'includes', 'contain', 'contains']) Object.defineProperty(P, w, chainable('_include', true));
          for (const w of ['a', 'an']) Object.defineProperty(P, w, chainable('_a', false));
          Assertion.validate = validate;
          return Assertion;
          };

          // JSON Schema (draft 4 to 2020-12 core keywords, OpenAPI's nullable) for .jsonSchema: the problems found, each with its path.
          // NOTE: no format checks, remote $refs, if/then/else or dependent* keywords; a library such as ajv if those matter.
          const kind = v => v === null ? 'null' : Array.isArray(v) ? 'array' : typeof v === 'number' ? (Number.isInteger(v) ? 'integer' : 'number') : typeof v;
          const own = (o, k) => Object.prototype.hasOwnProperty.call(o, k);
          const validate = (v, s, path = '$', root = s, errs = []) => {
            const fail = m => { errs.push(path + ': ' + m); return errs; };
            if (s === true || s == null) return errs;
            if (s === false) return fail('no value is allowed here');
            if (s.$ref !== undefined) {
              const target = String(s.$ref).replace(/^#\/?/, '').split('/').filter(Boolean)
                .reduce((o, k) => o == null ? undefined : o[decodeURIComponent(k).replace(/~1/g, '/').replace(/~0/g, '~')], root);
              return target === undefined ? fail('unresolved $ref ' + s.$ref) : validate(v, target, path, root, errs);
            }
            const t = kind(v);
            if (s.type !== undefined) {
              const types = [].concat(s.type, s.nullable ? ['null'] : []);
              if (!types.some(x => x === t || x === 'number' && t === 'integer')) return fail('expected ' + types.join(' or ') + ', got ' + t);
            }
            if (s.enum && !s.enum.some(e => deepEq(e, v))) fail('expected one of ' + fmt(s.enum) + ', got ' + fmt(v));
            if (own(s, 'const') && !deepEq(s.const, v)) fail('expected ' + fmt(s.const) + ', got ' + fmt(v));
            if (typeof v === 'number') {
              if (s.minimum !== undefined && (s.exclusiveMinimum === true ? v <= s.minimum : v < s.minimum)) fail(v + ' is below the minimum ' + s.minimum);
              if (s.maximum !== undefined && (s.exclusiveMaximum === true ? v >= s.maximum : v > s.maximum)) fail(v + ' is above the maximum ' + s.maximum);
              if (typeof s.exclusiveMinimum === 'number' && v <= s.exclusiveMinimum) fail(v + ' is not above ' + s.exclusiveMinimum);
              if (typeof s.exclusiveMaximum === 'number' && v >= s.exclusiveMaximum) fail(v + ' is not below ' + s.exclusiveMaximum);
              if (s.multipleOf && Math.abs(v / s.multipleOf - Math.round(v / s.multipleOf)) > 1e-9) fail(v + ' is not a multiple of ' + s.multipleOf);
            }
            if (typeof v === 'string') {
              const n = [...v].length;
              if (s.minLength !== undefined && n < s.minLength) fail('shorter than ' + s.minLength + ' characters');
              if (s.maxLength !== undefined && n > s.maxLength) fail('longer than ' + s.maxLength + ' characters');
              if (s.pattern !== undefined && !new RegExp(s.pattern, 'u').test(v)) fail(fmt(v) + ' does not match ' + s.pattern);
            }
            if (Array.isArray(v)) {
              if (s.minItems !== undefined && v.length < s.minItems) fail('fewer than ' + s.minItems + ' items');
              if (s.maxItems !== undefined && v.length > s.maxItems) fail('more than ' + s.maxItems + ' items');
              if (s.uniqueItems && v.some((x, i) => v.findIndex(y => deepEq(x, y)) !== i)) fail('items are not unique');
              const tuple = Array.isArray(s.prefixItems) ? s.prefixItems : Array.isArray(s.items) ? s.items : null;
              const rest = tuple ? (Array.isArray(s.items) ? s.additionalItems : s.items) : s.items;
              v.forEach((x, i) => {
                const item = tuple && i < tuple.length ? tuple[i] : rest;
                if (item !== undefined) validate(x, item, path + '[' + i + ']', root, errs);
              });
              if (s.contains !== undefined && !v.some(x => validate(x, s.contains, path, root, []).length === 0)) fail('no item matches "contains"');
            }
            if (t === 'object') {
              const props = s.properties || {}, patterns = s.patternProperties || {}, keys = Object.keys(v);
              (s.required || []).forEach(k => { if (!own(v, k)) fail('missing required property ' + fmt(k)); });
              if (s.minProperties !== undefined && keys.length < s.minProperties) fail('fewer than ' + s.minProperties + ' properties');
              if (s.maxProperties !== undefined && keys.length > s.maxProperties) fail('more than ' + s.maxProperties + ' properties');
              keys.forEach(k => {
                const p = path + (/^[A-Za-z_$][\w$]*$/.test(k) ? '.' + k : '[' + JSON.stringify(k) + ']');
                let matched = own(props, k);
                if (matched) validate(v[k], props[k], p, root, errs);
                Object.keys(patterns).forEach(re => { if (new RegExp(re, 'u').test(k)) { matched = true; validate(v[k], patterns[re], p, root, errs); } });
                if (matched || s.additionalProperties === undefined || s.additionalProperties === true) return;
                if (s.additionalProperties === false) errs.push(p + ': property is not allowed');
                else validate(v[k], s.additionalProperties, p, root, errs);
              });
            }
            if (s.allOf) s.allOf.forEach(x => validate(v, x, path, root, errs));
            if (s.anyOf && !s.anyOf.some(x => validate(v, x, path, root, []).length === 0)) fail('matches none of "anyOf"');
            if (s.oneOf) {
              const n = s.oneOf.filter(x => validate(v, x, path, root, []).length === 0).length;
              if (n !== 1) fail('matches ' + n + ' of "oneOf" (exactly 1 expected)');
            }
            if (s.not !== undefined && validate(v, s.not, path, root, []).length === 0) fail('must not match "not"');
            return errs;
          };

          const norm = h => {
            if (typeof h === 'string') { const i = h.indexOf(':'); return { key: h.slice(0, i).trim(), value: h.slice(i + 1).trim(), enabled: true }; }
            return { key: String(h.key), value: str(h.value), enabled: h.enabled !== false && !h.disabled };
          };
          // Headers (case-insensitive names) and, with ci false, query params, form fields and auth parameters. _c: change hook.
          class HeaderList {
            constructor(items, n, ci) { this._h = items || []; this._n = n || norm; this._ci = ci !== false; }
            _k(k) { return this._ci ? String(k).toLowerCase() : String(k); }
            _find(k) { k = this._k(k); return this._h.filter(h => h.enabled !== false && this._k(h.key) === k); }
            get(k) { const f = this._find(k); return f.length ? f[0].value : undefined; }
            has(k) { return this._find(k).length > 0; }
            add(h) { this._h.push(this._n(h)); this._c && this._c(); }
            upsert(h) {
              h = this._n(h);
              const f = this._find(h.key);
              if (f.length) { f[0].value = h.value; if (h.src !== undefined) f[0].src = h.src; } else this._h.push(h);
              this._c && this._c();
            }
            remove(k) {
              const match = typeof k === 'function' ? k : (k = this._k(k), h => this._k(h.key) === k);
              this._h = this._h.filter(h => !match(h));
              this._c && this._c();
            }
            all() { return this._h.filter(h => h.enabled !== false); }
            each(fn) { this.all().forEach(fn); }
            count() { return this.all().length; }
            toObject() { const o = {}; this.all().forEach(h => { o[h.key] = h.value; }); return o; }
          }
          // [{ key, value }] from a HeaderList (kept as is), an array of items or "Key: value" strings, or a name → value object.
          const toPairs = (v, n) => v == null ? [] : v instanceof HeaderList ? v._h
            : Array.isArray(v) ? v.map(n || norm) : Object.keys(v).map(k => (n || norm)({ key: k, value: v[k] }));

          const makeResponse = (r, touch) => {
            const headers = new HeaderList(r.headers);
            headers._c = touch;
            touch = touch || (() => {});
            return {
              get code() { return r.code; },
              get status() { return r.status; },
              responseTime: r.responseTime, responseSize: r.responseSize,
              headers,
              text: () => r.body,
              json: () => JSON.parse(r.body),
              setBody(v) { r.body = str(v); r.bodySet = true; touch(); },
              setStatus(code, reason) {
                const c = Math.trunc(Number(code));
                if (!(c >= 100 && c <= 999)) throw new Error('setStatus: invalid status code ' + code);
                r.code = c;
                r.status = reason === undefined ? __pf_reason(c) : String(reason);
                touch();
              },
              get to() { return responseTo(r, headers, false); },
            };
          };

          // pf.response.to.have.* / .to.be.* (Postman's response assertions); .to.not negates them.
          const responseTo = (r, headers, neg) => {
            const check = (ok, msg) => { if (!!ok === neg) throw new AssertionError('expected response to ' + (neg ? 'not ' : '') + msg); };
            const json = () => { try { return { ok: true, v: JSON.parse(r.body) }; } catch (e) { return { ok: false }; } };
            const have = {
              status(n) { check(typeof n === 'number' ? r.code === n : r.status === n, 'have status ' + n + ' but got ' + r.code); },
              header(k, ...v) {
                if (!v.length) return check(headers.has(k), "have header '" + k + "'");
                const got = headers.get(k);
                check(got === str(v[0]), "have header '" + k + "' of " + fmt(str(v[0])) + (got === undefined ? '' : ' but got ' + fmt(got)));
              },
              body(v) {
                if (v === undefined) return check(r.body.length > 0, 'have a body');
                if (v instanceof RegExp) return check(v.test(r.body), 'have a body matching ' + v);
                check(r.body === str(v), 'have body ' + fmt(str(v)));
              },
              jsonBody(path, ...v) {
                const j = json();
                if (!j.ok || path === undefined) return check(j.ok, 'have a JSON body');
                if (typeof path === 'object') return check(deepEq(j.v, path), 'have JSON body ' + fmt(path));
                const got = at(j.v, path);
                if (!v.length) return check(got.found, 'have JSON body property ' + fmt(path));
                check(got.found && deepEq(got.v, v[0]), 'have JSON body property ' + fmt(path) + ' of ' + fmt(v[0]) + (got.found ? ' but got ' + fmt(got.v) : ''));
              },
              jsonSchema(schema) {
                const j = json(), errors = j.ok ? validate(j.v, schema) : ['the body is not JSON'];
                check(errors.length === 0, 'match the JSON schema' + (errors.length ? ': ' + errors.slice(0, 5).join('; ') : ''));
              },
            };
            const be = {};
            const range = (lo, hi, what) => () => check(r.code >= lo && r.code <= hi, 'be ' + what + ' but got ' + r.code);
            const code = (c, what) => () => check(r.code === c, 'be ' + what + ' (' + c + ') but got ' + r.code);
            for (const [name, get] of [['ok', range(200, 299, '2xx')], ['success', range(200, 299, '2xx')], ['info', range(100, 199, '1xx')],
              ['redirection', range(300, 399, '3xx')], ['clientError', range(400, 499, '4xx')], ['serverError', range(500, 599, '5xx')],
              ['error', range(400, 599, '4xx or 5xx')], ['created', code(201, 'created')], ['accepted', code(202, 'accepted')],
              ['noContent', code(204, 'no content')], ['badRequest', code(400, 'bad request')], ['unauthorized', code(401, 'unauthorized')],
              ['forbidden', code(403, 'forbidden')], ['notFound', code(404, 'not found')], ['rateLimited', code(429, 'rate limited')],
              ['json', () => check(json().ok, 'be JSON')], ['withBody', () => check(r.body.length > 0, 'have a body')]])
              Object.defineProperty(be, name, { get, enumerable: true });
            return { have, be, get not() { return responseTo(r, headers, !neg); } };
          };

          // Each class is built on first use of its member, so a script that only adds a header pays for none of the others.
          const list = (items, n) => new HeaderList(items, n, false);
          let requestClass, urlClass, bodyClass, authClass;
          const defineUrl = () => {
            // Escapes only what would break the query's structure; {{variables}} stay as typed.
            const enc = (s, re) => String(s).split(/(\{\{[^}]*\}\})/).map((p, i) => i % 2 ? p : p.replace(re, encodeURIComponent)).join('');
            const unparse = q => enc(q.key, /[&#=\s]/g) + (q.value == null ? '' : '=' + enc(q.value, /[&#\s]/g));
            const normQ = q => {
              if (typeof q !== 'string') return { ...norm(q), value: q.value == null ? null : str(q.value) };
              const i = q.indexOf('=');
              return { key: i < 0 ? q : q.slice(0, i), value: i < 0 ? null : q.slice(i + 1), enabled: true };
            };

            // The URL text is kept as is until the query is read; query edits then rewrite it.
            // NOTE: the query list holds the URL's own (enabled) params; RequestItem.DisabledParams stay untouched and unseen, and their
            // saved positions may shift if a script removes params before them. Merge them into the list if scripts need disabled rows.
            class Url {
              constructor(s) { this._raw = s; }
              _split() {
                let s = this._raw;
                const h = s.indexOf('#');
                this._hash = h < 0 ? '' : s.slice(h);
                if (h >= 0) s = s.slice(0, h);
                const q = s.indexOf('?');
                this._base = q < 0 ? s : s.slice(0, q);
                this._q = list(q < 0 ? [] : s.slice(q + 1).split('&').filter(p => p).map(normQ), normQ);
              }
              get query() { if (!this._q) this._split(); return this._q; }
              getQueryString() { return this.query.all().map(unparse).join('&'); }
              update(s) { this._raw = str(s); this._q = undefined; }
              toString() {
                if (!this._q) return this._raw;
                const qs = this.getQueryString();
                return this._base + (qs ? '?' + qs : '') + this._hash;
              }
              toJSON() { return this.toString(); }
            }
            // pf.request.url used to be a string: keep its common string methods working.
            for (const m of ['includes', 'startsWith', 'endsWith', 'indexOf', 'lastIndexOf', 'replace', 'replaceAll', 'split', 'slice',
              'substring', 'match', 'toLowerCase', 'toUpperCase', 'trim'])
              Url.prototype[m] = function (...a) { return String.prototype[m].apply(this.toString(), a); };
            Object.defineProperty(Url.prototype, 'length', { get() { return this.toString().length; } });
            return Url;
          };

          const defineBody = () => {
            // file: a kept file part's index in the model's list; src: a file part's path (checked against the workspace when applied).
            const normF = f => typeof f === 'string' ? norm(f)
              : { ...norm(f), type: f.type === 'file' ? 'file' : 'text', contentType: f.contentType, src: f.src == null ? undefined : str(f.src), file: f.file };
            // urlencoded and formdata are views of the model's one form list; file is the file (binary) body as { src }.
            return class Body {
              constructor(b) {
                this.mode = b.mode; this._raw = b.raw; this._form = list(b.form, normF); this._vars = b.variables;
                this._file = b.file == null ? undefined : { src: b.file };
              }
              get file() { return this._file; }
              set file(v) { if (v == null) { this._file = undefined; return; } this._file = typeof v === 'string' ? { src: v } : v; this.mode = 'file'; }
              get raw() { return this._raw; }
              set raw(v) { this._raw = v; if (this.mode === 'none' && v != null && v !== '') this.mode = 'raw'; }
              get urlencoded() { return this._form; }
              set urlencoded(v) { this._form = list(toPairs(v, normF), normF); this.mode = 'urlencoded'; }
              get formdata() { return this._form; }
              set formdata(v) { this._form = list(toPairs(v, normF), normF); this.mode = 'formdata'; }
              get graphql() {
                const b = this;
                return { get query() { return b._raw; }, set query(v) { b._raw = v; }, get variables() { return b._vars; }, set variables(v) { b._vars = v; } };
              }
              set graphql(v) { v = v || {}; this._raw = v.query; this._vars = v.variables; this.mode = 'graphql'; }
              update(o) {
                if (typeof o === 'string') o = { mode: this.mode === 'json' ? 'json' : 'raw', raw: o };
                o = o || {};
                if ('raw' in o) this.raw = o.raw;
                if (o.urlencoded !== undefined) this.urlencoded = o.urlencoded;
                if (o.formdata !== undefined) this.formdata = o.formdata;
                if (o.graphql !== undefined) this.graphql = o.graphql;
                if (o.file !== undefined) this.file = o.file;
                if (o.mode !== undefined) this.mode = String(o.mode);
              }
              toString() { return this._raw == null ? '' : str(this._raw); }
              _export() {
                const v = this._vars, f = this._file;
                return { mode: String(this.mode), raw: this._raw == null ? null : str(this._raw), form: this._form._h,
                  variables: v == null ? null : typeof v === 'string' ? v : JSON.stringify(v), file: f == null || f.src == null ? null : str(f.src) };
              }
            };
          };

          const defineAuth = () => {
            // One parameter list per type, as in Postman (auth.bearer, auth.basic, ...); the model keeps the current type's.
            class Auth {
              constructor(a) { this.type = a.type; this._p = { [a.type]: list(a.values) }; this._o = JSON.stringify(this._export()); }
              parameters() { return this._p[this.type] ??= list([]); }
              update(params, type) {
                if (type !== undefined) this.type = String(type);
                const l = this.parameters();
                toPairs(params).forEach(p => l.upsert(p));
              }
              use(type, params) { this.type = String(type); this._p[this.type] = list(toPairs(params)); }
              clear(type) { if (type === undefined || type === this.type) this.type = 'noauth'; }
              toJSON() { return { type: this.type, [this.type]: this.parameters().all() }; }
              _export() { return { type: String(this.type), values: this.type === 'noauth' ? [] : this.parameters()._h }; }
            }
            for (const t of ['basic', 'bearer', 'apikey', 'digest', 'ntlm', 'oauth2'])
              Object.defineProperty(Auth.prototype, t, { get() { return this._p[t] ??= list([]); } });
            return Auth;
          };

          const defineRequest = () => class Request {
            constructor(rq) { this._rq = rq; this.method = rq.method; this.headers = new HeaderList(rq.headers); }
            get url() { return this._url ??= new (urlClass ??= defineUrl())(this._rq.url); }
            // A string is kept as text until url is read again.
            set url(v) { if (urlClass && v instanceof urlClass) this._url = v; else { this._url = undefined; this._rq.url = str(v); } }
            get body() { return this._body ??= new (bodyClass ??= defineBody())(JSON.parse(__pf_body())); }
            set body(v) { this.body.update(v); }
            get auth() { return this._auth ??= new (authClass ??= defineAuth())(JSON.parse(__pf_auth())); }
            set auth(v) { v == null ? this.auth.clear() : this.auth.use(v.type, v[v.type]); }
            _export() {
              const m = String(this.method), a = this._auth && this._auth._export();
              return {
                url: this._url === undefined ? this._rq.url : String(this._url), method: m === this._rq.method ? m : m.toUpperCase(),
                headers: this.headers._h, body: this._body && this._body._export(), auth: a && JSON.stringify(a) !== this._auth._o ? a : null,
              };
            }
          };

          // Built on first pf.visualizer.set.
          // NOTE: a Handlebars subset ({{path}}, {{{raw}}}, {{&raw}}, #each/#if/#unless/#with with {{else}}, @index/@key/@first/@last/@root,
          // ../ and comments): no helpers, partials or whitespace control. The template runs no script (no pf.getData); the HTML is rendered
          // here and handed over as is. Swap in a full Handlebars build if scripts need more.
          let render;
          const defineTemplates = () => {
            const entities = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#x27;', '`': '&#x60;', '=': '&#x3D;' };
            const esc = v => String(v).replace(/[&<>"'`=]/g, c => entities[c]);
            const blocks = ['each', 'if', 'unless', 'with'];
            const parse = t => {
              const root = { yes: [] }, stack = [root], re = /\{\{\{\s*([\s\S]*?)\s*\}\}\}|\{\{\s*([\s\S]*?)\s*\}\}/g;
              const out = () => { const n = stack[stack.length - 1]; return n.e ? n.no : n.yes; };
              let last = 0, m;
              while ((m = re.exec(t))) {
                if (m.index > last) out().push(t.slice(last, m.index));
                last = re.lastIndex;
                if (m[1] !== undefined) { out().push({ v: m[1], raw: true }); continue; }
                const tag = m[2], c = tag[0];
                if (c === '!') continue;
                if (c === '#') {
                  const [name, ...arg] = tag.slice(1).trim().split(/\s+/);
                  if (!blocks.includes(name)) throw new Error('pf.visualizer: unsupported block {{#' + name + '}}');
                  const n = { b: name, arg: arg.join(' '), yes: [], no: [] };
                  out().push(n);
                  stack.push(n);
                } else if (c === '/') {
                  const n = stack.pop();
                  if (stack.length === 0 || n.b !== tag.slice(1).trim()) throw new Error('pf.visualizer: unexpected {{' + tag + '}}');
                } else if (tag === 'else') {
                  if (stack.length < 2) throw new Error('pf.visualizer: {{else}} outside a block');
                  stack[stack.length - 1].e = true;
                } else out().push(c === '&' ? { v: tag.slice(1).trim(), raw: true } : { v: tag });
              }
              if (stack.length > 1) throw new Error('pf.visualizer: unclosed {{#' + stack[stack.length - 1].b + '}}');
              if (last < t.length) root.yes.push(t.slice(last));
              return root.yes;
            };
            const lookup = (path, f) => {
              while (path.startsWith('../')) { f = f.parent || f; path = path.slice(3); }
              if (path === 'this' || path === '.') return f.ctx;
              const segs = path.split('.');
              let v = segs[0].startsWith('@') ? f[segs.shift()] : f.ctx;
              if (segs[0] === 'this') segs.shift();
              for (const k of segs) { if (v == null) return undefined; v = v[k]; }
              return v;
            };
            const truthy = v => Array.isArray(v) ? v.length > 0 : !!v;
            const run = (nodes, f) => {
              let s = '';
              for (const n of nodes) {
                if (typeof n === 'string') { s += n; continue; }
                const v = lookup(n.v ?? n.arg, f);
                if (n.v !== undefined) s += v == null ? '' : n.raw ? String(v) : esc(v);
                else if (n.b === 'if' || n.b === 'unless') s += run(truthy(v) === (n.b === 'if') ? n.yes : n.no, f);
                else if (n.b === 'with') s += truthy(v) ? run(n.yes, { ...f, ctx: v, parent: f }) : run(n.no, f);
                else {
                  const keys = v !== null && typeof v === 'object' ? Array.isArray(v) ? v.map((_, i) => i) : Object.keys(v) : [];
                  if (keys.length === 0) s += run(n.no, f);
                  keys.forEach((k, i) => {
                    s += run(n.yes, { ctx: v[k], parent: f, '@root': f['@root'], '@index': i, '@key': k, '@first': i === 0, '@last': i === keys.length - 1 });
                  });
                }
              }
              return s;
            };
            return (t, data) => run(parse(t), { ctx: data, '@root': data });
          };

          class Scope {
            constructor(name) { this._s = name; }
            // The active environment's name (undefined without one, and for the other scopes).
            get name() { return this._s === 'environment' && __pf_envname !== null ? __pf_envname : undefined; }
            get(k) { const v = __pf_get(this._s, String(k)); return v === null ? undefined : v; }
            has(k) { return __pf_get(this._s, String(k)) !== null; }
            set(k, v) { __pf_set(this._s, String(k), str(v)); }
            unset(k) { __pf_unset(this._s, String(k)); }
            clear() { __pf_clear(this._s); }
            toObject() { return JSON.parse(__pf_all(this._s)); }
            replaceIn(t) { return __pf_resolve(str(t)); }
          }

          // pf.request / pf.response are parsed on first use; __pf_export returns null when neither was touched (no cost then).
          let request, rs, response, responseChanged = false, info;
          globalThis.__pf_export = () => (pending.forEach(n => __pf_test(n, false, 'the test never finished')), request === undefined && !responseChanged ? null : JSON.stringify({
            request: request && request._export(),
            response: responseChanged ? { code: rs.code, status: rs.status, headers: response.headers._h, body: rs.bodySet ? rs.body : null } : null,
          }));

          // Timers run once the script's own code is done, in due order; the host calls __pf_tick until none is left.
          const timers = [];
          let timerId = 0;
          const addTimer = (repeat, fn, ms, args) => {
            if (typeof fn !== 'function') throw new TypeError('setTimeout / setInterval need a function');
            ms = Math.max(0, Number(ms) || 0);
            timers.push({ id: ++timerId, at: Date.now() + ms, every: repeat ? Math.max(1, ms) : 0, fn, args });
            return timerId;
          };
          globalThis.setTimeout = (fn, ms, ...args) => addTimer(false, fn, ms, args);
          globalThis.setInterval = (fn, ms, ...args) => addTimer(true, fn, ms, args);
          globalThis.clearTimeout = globalThis.clearInterval = id => {
            const i = timers.findIndex(t => t.id === id);
            if (i >= 0) timers.splice(i, 1);
          };
          globalThis.__pf_tick = () => {
            if (timers.length === 0) return false;
            const t = timers.reduce((a, b) => b.at < a.at ? b : a);
            __pf_sleep(t.at - Date.now());
            if (t.every) t.at = Date.now() + t.every; else clearTimeout(t.id);
            t.fn(...t.args);
            return true;
          };

          const pending = new Set();
          // A settled promise of what the host call returned (it blocks): .then callbacks run before the script ends.
          const answer = (json, cb) => {
            const r = JSON.parse(json);
            const err = r.error === undefined ? null : new Error(r.error), res = err || r.response === null ? null : makeResponse(r.response);
            if (typeof cb === 'function') { cb(err, res); return; }
            return err ? Promise.reject(err) : Promise.resolve(res);
          };

          const sendBody = b => {
            if (b == null) return null;
            if (typeof b === 'string') return { mode: 'raw', raw: b };
            const mode = b.mode;
            if (mode === 'urlencoded' || mode === 'formdata') {
              // File parts ({ type: 'file', src }) are checked against the workspace before the send (ScriptFiles).
              const form = toPairs(b[mode], f => typeof f === 'string' ? norm(f)
                : { ...norm(f), type: mode === 'formdata' && f.type === 'file' ? 'file' : 'text', contentType: f.contentType, src: f.src == null ? undefined : str(f.src) });
              return { mode, form };
            }
            if (mode === 'graphql') {
              const g = b.graphql || {}, v = g.variables;
              return { mode, raw: str(g.query), variables: v == null ? null : typeof v === 'string' ? v : JSON.stringify(v) };
            }
            if (mode === 'file') {
              const f = b.file, src = f == null ? null : typeof f === 'string' ? f : f.src;
              if (src == null || src === '') throw new Error('pf.sendRequest: a file body needs file.src');
              return { mode, file: str(src) };
            }
            if (mode === 'raw' || b.raw != null)
              return { mode: b.options && b.options.raw && b.options.raw.language === 'json' ? 'json' : 'raw', raw: str(b.raw) };
            return { mode: 'raw', raw: JSON.stringify(b) };
          };

          const setNextRequest = n => __pf_next(n == null ? null : String(n));
          globalThis.pf = {
            variables: new Scope('variables'),
            environment: new Scope('environment'),
            collectionVariables: new Scope('collectionVariables'),
            globals: new Scope('globals'),
            iterationData: new Scope('iterationData'),
            get request() { return request ??= new (requestClass ??= defineRequest())(JSON.parse(__pf_request())); },
            get response() {
              if (rs === undefined) {
                rs = JSON.parse(__pf_response());
                response = rs === null ? undefined : makeResponse(rs, () => { responseChanged = true; });
              }
              return response;
            },
            test(name, fn) {
              name = String(name);
              const pass = () => { pending.delete(name); __pf_test(name, true, null); };
              const fail = e => { pending.delete(name); __pf_test(name, false, e && e.message !== undefined ? String(e.message) : String(e)); };
              try {
                // An async test, or one taking a done callback, is recorded when it finishes.
                const r = fn.length > 0 ? new Promise((ok, no) => fn(e => e ? no(e) : ok())) : fn();
                if (r === null || typeof r !== 'object' || typeof r.then !== 'function') return pass();
                pending.add(name);
                return r.then(pass, fail);
              } catch (e) { fail(e); }
            },
            expect: v => new (assertionClass ??= defineAssertion())(v),
            sendRequest(req, cb) {
              const spec = typeof req === 'string' ? { url: req } : req, a = spec.auth;
              return answer(__pf_send(JSON.stringify({
                url: String(spec.url), method: spec.method || 'GET', headers: toPairs(spec.header || spec.headers), body: sendBody(spec.body),
                auth: a == null ? null : { type: String(a.type), values: toPairs(a[a.type]) }, timeout: spec.timeout,
              })), cb);
            },
            sleep(ms) { __pf_sleep(Number(ms)); },
            // The cookies sent to the request's URL.
            cookies: {
              toObject() { const o = {}; JSON.parse(__pf_cookies()).forEach(c => { o[c.key] = c.value; }); return o; },
              get(name) { const o = this.toObject(); return own(o, name) ? o[name] : undefined; },
              has(name) { return own(this.toObject(), name); },
              set(name, value) { __pf_cookie_set(String(name), str(value)); },
              unset(name) { __pf_cookie_set(String(name), null); },
            },
            sql: {
              query(connection, sql, params) {
                return JSON.parse(__pf_sql(String(connection), String(sql), params == null ? null : JSON.stringify(params)));
              },
            },
            visualizer: {
              set(template, data) { __pf_vis((render ??= defineTemplates())(str(template), data === undefined ? {} : data)); },
              clear() { __pf_vis(null); },
            },
            execution: { setNextRequest, skipRequest() { __pf_skip(); }, runRequest(target, cb) { return answer(__pf_run(String(target)), cb); } },
            // eventName ('prerequest' or 'test'), iteration, iterationCount, requestName, requestId.
            get info() { return info ??= JSON.parse(__pf_info()); },
          };
          pf.test.skip = name => __pf_log('info', 'Skipped test: ' + name);
          // Imported Postman scripts and workspaces written before the rename still call pm.* and postman.*.
          globalThis.pm = globalThis.pf;
          globalThis.postman = { setNextRequest };
          const log = level => (...a) => __pf_log(level, a.map(show).join(' '));
          globalThis.console = { log: log('log'), info: log('info'), warn: log('warn'), error: log('error'), debug: log('debug') };
        })();
        """;
}
