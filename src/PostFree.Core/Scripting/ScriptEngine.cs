using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Acornima.Ast;
using Jint;
using Jint.Native;
using Jint.Runtime.Interop;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Sql;
using PostFree.Core.Storage;

namespace PostFree.Core.Scripting;

/// <summary>One <c>pm.sendRequest</c> call, success or failure. <paramref name="ConsoleIndex"/> is the console line count when it finished,
/// so a log can interleave exchanges with console lines; <paramref name="Url"/> is the resolved URL.</summary>
public sealed record ScriptExchange(int ConsoleIndex, string Method, string Url, ResponseData? Response, string? Error, DateTimeOffset At);

/// <summary>Mutable state shared by the scripts of one request run.</summary>
public sealed class ScriptContext(VariableContext vars, RequestItem request)
{
    public VariableContext Vars { get; } = vars;
    /// <summary>The working clone; pre-request scripts mutate it via <c>pm.request</c>.</summary>
    public RequestItem Request { get; } = request;
    /// <summary>Null during pre-request scripts. Replaced when a post-response script changes the response.</summary>
    public ResponseData? Response { get; set; }
    /// <summary>The response as received; set only once a post-response script changed <see cref="Response"/>.</summary>
    public ResponseData? OriginalResponse { get; set; }
    /// <summary>HTML from the last <c>pm.visualizer.set</c>; null if never called or cleared.</summary>
    public string? Visualizer { get; set; }
    public List<TestResult> Tests { get; } = [];
    public List<string> Console { get; } = [];
    /// <summary><c>pm.sendRequest</c> calls in order.</summary>
    public List<ScriptExchange> Exchanges { get; } = [];
    /// <summary>True once a script called setNextRequest; <see cref="NextRequest"/> null then means stop.</summary>
    public bool HasNextRequest { get; set; }
    public string? NextRequest { get; set; }
}

/// <summary>Runs one script in a fresh sandboxed Jint engine (no CLR access) exposing a Postman-compatible <c>pm</c> subset.
/// Limits and capabilities come from <see cref="HttpEngine.ScriptOptions"/>; an explicit <paramref name="timeout"/> wins over its TimeoutMs.</summary>
public sealed class ScriptEngine(HttpEngine http, TimeSpan? timeout = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    const int MaxCachedScripts = 500;

    /// <summary>Parsed on first run, not at type load (keeps app startup free of Jint parsing).</summary>
    static readonly Lazy<Prepared<Script>> Prelude = new(() => Engine.PrepareScript(PreludeJs, "prelude"));
    /// <summary>Parsed user scripts by strictness and source text. Prepared scripts are immutable and shareable across engines.</summary>
    static readonly ConcurrentDictionary<(bool Strict, string Script), Prepared<Script>> Parsed = new();

    static Prepared<Script> Prepare(string script, bool strict)
    {
        if (Parsed.TryGetValue((strict, script), out var prepared)) return prepared;
        // NOTE: crude bound: clears the whole cache when full instead of evicting LRU. Fine below ~500 distinct scripts.
        if (Parsed.Count >= MaxCachedScripts) Parsed.Clear();
        return Parsed[(strict, script)] = Engine.PrepareScript(script, "script", strict);
    }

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

        // The prelude's one way out: __pf('op', ...). One global instead of a delegate per operation: each global set costs a run
        // ~0.7 us, which made 18 of them a third of a short script's run.
        engine.SetValue("__pf", new ClrFunction(engine, "__pf", (_, a) =>
        {
            string? S(int i) => i < a.Length && !a[i].IsNull() && !a[i].IsUndefined() ? a[i].ToString() : null;
            switch (S(0))
            {
                case "get": return Text(S(1) == "variables" ? vars.Get(S(2)!) : Scope(vars, S(1)!).GetValueOrDefault(S(2)!));
                case "set":
                    Scope(vars, S(1)!)[S(2)!] = S(3)!;
                    vars.ScriptWritten.Add(S(2)!);
                    break;
                case "unset":
                    Scope(vars, S(1)!).Remove(S(2)!);
                    vars.ScriptWritten.Add(S(2)!); // another scope's value shows through now
                    break;
                case "clear":
                    var values = Scope(vars, S(1)!);
                    vars.ScriptWritten.UnionWith(values.Keys);
                    values.Clear();
                    break;
                case "all": return Text(JsonSerializer.Serialize(S(1) == "variables" ? Merged(vars) : Scope(vars, S(1)!)));
                case "resolve": return Text(vars.Resolve(S(1)));
                case "log":
                    ctx.Console.Add(S(1) == "log" ? S(2)! : $"[{S(1)}] {S(2)}");
                    break;
                case "test":
                    ctx.Tests.Add(new TestResult(S(1)!, a[2].AsBoolean(), S(3)));
                    break;
                case "next":
                    (ctx.HasNextRequest, ctx.NextRequest) = (true, S(1));
                    break;
                case "send":
                    if (!so.AllowSendRequest) throw new InvalidOperationException("pm.sendRequest is disabled in Preferences → Scripting.");
                    return Text(Send(S(1)!, ctx, ct));
                case "sql": return Text(Sql(S(1)!, S(2)!, S(3), vars, limit, ct));
                case "btoa": return Text(Convert.ToBase64String(Encoding.Latin1.GetBytes(S(1)!)));
                case "atob": return Text(Encoding.Latin1.GetString(Convert.FromBase64String(S(1)!)));
                case "vis":
                    ctx.Visualizer = S(1);
                    break;
                case "reason": return Text(Reason((int)a[1].AsNumber()));
                // Serialized only when the script reads pm.request (its body and auth: only when read) / pm.response.
                case "request": return Text(JsonSerializer.Serialize(new RequestDto(ctx.Request.Url, ctx.Request.Method, ctx.Request.Headers, null, null), WorkspaceStore.Json));
                case "body": return Text(JsonSerializer.Serialize(ToDto(ctx.Request.Body), WorkspaceStore.Json));
                case "auth": return Text(JsonSerializer.Serialize(ToDto(ctx.Request.EffectiveAuth()), WorkspaceStore.Json));
                case "response": return Text(ctx.Response is null ? "null" : JsonSerializer.Serialize(ToDto(ctx.Response), WorkspaceStore.Json));
                default: throw new InvalidOperationException($"Unknown host operation '{S(0)}'.");
            }
            return JsValue.Undefined;
        }));

        try
        {
            engine.Execute(Prelude.Value);
            if (ScriptLibraries.Mentioned(script)) ScriptLibraries.Install(engine);
            engine.Execute(Prepare(script, so.StrictMode));
            // Null unless the script touched pm.request or changed pm.response: no cost otherwise.
            if (engine.Invoke("__pf_export") is var exported && exported.IsString()) Apply(ctx, exported.AsString(), Files(vars, "pm.request.body"));
            return null;
        }
        catch (TimeoutException)
        {
            return $"Script timed out after {limit.TotalSeconds:0.###}s.";
        }
        catch (Exception ex)
        {
            // Any failure of user code (JS throw, parse error, limits, cancellation) is a script error, not a crash.
            return ex.Message;
        }
    }

    static JsValue Text(string? s) => s is null ? JsValue.Null : JsString.Create(s);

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
            var files = Files(vars, "pm.sendRequest");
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
            return Failed($"pm.sendRequest timed out after {timeoutMs} ms.");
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

    /// <summary>
    /// <c>pm.sql.query</c>: one read-only statement against a workspace connection (<see cref="SqlScript"/>), at most
    /// <see cref="SqlScript.MaxRows"/> rows. Sync over async like <see cref="Send"/>; the wait is bounded by what is left of the script
    /// timeout, so a slow query can't hold the script past it.
    /// </summary>
    string Sql(string name, string sql, string? args, VariableContext vars, TimeSpan limit, CancellationToken ct)
    {
        if (http.SqlConnections is not { } connections) throw new InvalidOperationException("pm.sql.query is not available here (no workspace connections).");
        var target = connections(name, vars.Resolve) ?? throw new InvalidOperationException($"pm.sql.query: no database connection named \"{name}\".");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (limit > TimeSpan.Zero) cts.CancelAfter(limit);
        try { return Task.Run(() => SqlScript.QueryAsync(target, sql, SqlScript.Args(args), SqlScript.MaxRows, cts.Token), cts.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"pm.sql.query timed out after {limit.TotalSeconds:0.###}s (the script timeout).");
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
            if (q.Body is { } b) // null when the script never read pm.request.body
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

          class AssertionError extends Error { constructor(m) { super(m); this.name = 'AssertionError'; } }

          // Built on first pm.expect: ~40% of the prelude's cost, and most pre-request scripts never assert.
          let assertionClass;
          const defineAssertion = () => {
          class Assertion {
            constructor(obj) { this._obj = obj; this._not = false; this._deep = false; }
            _assert(ok, msg) {
              if (!!ok === this._not) throw new AssertionError('expected ' + fmt(this._obj) + ' to ' + (this._not ? 'not ' : '') + msg);
              return this;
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
            include(v) {
              const o = this._obj;
              const ok = typeof o === 'string' ? o.includes(v)
                : Array.isArray(o) ? o.some(x => deepEq(x, v))
                : o !== null && typeof o === 'object' && v !== null && typeof v === 'object' ? Object.keys(v).every(k => deepEq(o[k], v[k]))
                : false;
              return this._assert(ok, 'include ' + fmt(v));
            }
            property(name, ...val) {
              const o = this._obj;
              const has = o !== null && o !== undefined && name in Object(o);
              if (val.length) this._assert(has && deepEq(o[name], val[0]), 'have property ' + fmt(name) + ' of ' + fmt(val[0]));
              else this._assert(has, 'have property ' + fmt(name));
              return this._not ? this : new Assertion(o[name]);
            }
            lengthOf(n) {
              const o = this._obj, l = o == null ? undefined : o.length !== undefined ? o.length : o.size;
              return this._assert(l === n, 'have length ' + n + ' (got ' + l + ')');
            }
            match(re) { return this._assert(re.test(String(this._obj)), 'match ' + re); }
            a(type) { return this._assert(typeOf(this._obj) === String(type).toLowerCase(), 'be a ' + type); }
          }
          const P = Assertion.prototype;
          for (const [alias, target] of [['equals', 'equal'], ['eq', 'equal'], ['eqls', 'eql'], ['an', 'a'], ['includes', 'include'],
            ['contain', 'include'], ['contains', 'include'], ['gt', 'above'], ['greaterThan', 'above'], ['lt', 'below'],
            ['lessThan', 'below'], ['gte', 'least'], ['lte', 'most'], ['matches', 'match']])
            P[alias] = P[target];
          for (const w of ['to', 'be', 'been', 'is', 'that', 'which', 'and', 'has', 'have', 'with', 'at', 'of', 'same', 'does'])
            Object.defineProperty(P, w, { get() { return this; } });
          return Assertion;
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
                r.status = reason === undefined ? __pf('reason', c) : String(reason);
                touch();
              },
              to: {
                have: {
                  status(n) {
                    if (typeof n === 'number' ? r.code !== n : r.status !== n)
                      throw new AssertionError('expected response to have status ' + n + ' but got ' + r.code);
                  },
                  header(k) {
                    if (!headers.has(k)) throw new AssertionError("expected response to have header '" + k + "'");
                  },
                },
                be: {
                  get ok() { if (r.code < 200 || r.code > 299) throw new AssertionError('expected response to be 2xx but got ' + r.code); },
                },
              },
            };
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
            // pm.request.url used to be a string: keep its common string methods working.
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
            get body() { return this._body ??= new (bodyClass ??= defineBody())(JSON.parse(__pf('body'))); }
            set body(v) { this.body.update(v); }
            get auth() { return this._auth ??= new (authClass ??= defineAuth())(JSON.parse(__pf('auth'))); }
            set auth(v) { v == null ? this.auth.clear() : this.auth.use(v.type, v[v.type]); }
            _export() {
              const m = String(this.method), a = this._auth && this._auth._export();
              return {
                url: this._url === undefined ? this._rq.url : String(this._url), method: m === this._rq.method ? m : m.toUpperCase(),
                headers: this.headers._h, body: this._body && this._body._export(), auth: a && JSON.stringify(a) !== this._auth._o ? a : null,
              };
            }
          };

          // Built on first pm.visualizer.set.
          // NOTE: a Handlebars subset ({{path}}, {{{raw}}}, {{&raw}}, #each/#if/#unless/#with with {{else}}, @index/@key/@first/@last/@root,
          // ../ and comments): no helpers, partials or whitespace control. The template runs no script (no pm.getData); the HTML is rendered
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
                  if (!blocks.includes(name)) throw new Error('pm.visualizer: unsupported block {{#' + name + '}}');
                  const n = { b: name, arg: arg.join(' '), yes: [], no: [] };
                  out().push(n);
                  stack.push(n);
                } else if (c === '/') {
                  const n = stack.pop();
                  if (stack.length === 0 || n.b !== tag.slice(1).trim()) throw new Error('pm.visualizer: unexpected {{' + tag + '}}');
                } else if (tag === 'else') {
                  if (stack.length < 2) throw new Error('pm.visualizer: {{else}} outside a block');
                  stack[stack.length - 1].e = true;
                } else out().push(c === '&' ? { v: tag.slice(1).trim(), raw: true } : { v: tag });
              }
              if (stack.length > 1) throw new Error('pm.visualizer: unclosed {{#' + stack[stack.length - 1].b + '}}');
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
            get(k) { const v = __pf('get', this._s, String(k)); return v === null ? undefined : v; }
            has(k) { return __pf('get', this._s, String(k)) !== null; }
            set(k, v) { __pf('set', this._s, String(k), str(v)); }
            unset(k) { __pf('unset', this._s, String(k)); }
            clear() { __pf('clear', this._s); }
            toObject() { return JSON.parse(__pf('all', this._s)); }
            replaceIn(t) { return __pf('resolve', str(t)); }
          }

          // pm.request / pm.response are parsed on first use; __pf_export returns null when neither was touched (no cost then).
          let request, rs, response, responseChanged = false;
          globalThis.__pf_export = () => request === undefined && !responseChanged ? null : JSON.stringify({
            request: request && request._export(),
            response: responseChanged ? { code: rs.code, status: rs.status, headers: response.headers._h, body: rs.bodySet ? rs.body : null } : null,
          });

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
              if (src == null || src === '') throw new Error('pm.sendRequest: a file body needs file.src');
              return { mode, file: str(src) };
            }
            if (mode === 'raw' || b.raw != null)
              return { mode: b.options && b.options.raw && b.options.raw.language === 'json' ? 'json' : 'raw', raw: str(b.raw) };
            return { mode: 'raw', raw: JSON.stringify(b) };
          };

          const setNextRequest = n => __pf('next', n == null ? null : String(n));
          globalThis.pm = {
            variables: new Scope('variables'),
            environment: new Scope('environment'),
            collectionVariables: new Scope('collectionVariables'),
            globals: new Scope('globals'),
            iterationData: new Scope('iterationData'),
            get request() { return request ??= new (requestClass ??= defineRequest())(JSON.parse(__pf('request'))); },
            get response() {
              if (rs === undefined) {
                rs = JSON.parse(__pf('response'));
                response = rs === null ? undefined : makeResponse(rs, () => { responseChanged = true; });
              }
              return response;
            },
            test(name, fn) {
              try { fn(); __pf('test', String(name), true, null); }
              catch (e) { __pf('test', String(name), false, e && e.message !== undefined ? String(e.message) : String(e)); }
            },
            expect: v => new (assertionClass ??= defineAssertion())(v),
            sendRequest(req, cb) {
              const spec = typeof req === 'string' ? { url: req } : req, a = spec.auth;
              const r = JSON.parse(__pf('send', JSON.stringify({
                url: String(spec.url), method: spec.method || 'GET', headers: toPairs(spec.header || spec.headers), body: sendBody(spec.body),
                auth: a == null ? null : { type: String(a.type), values: toPairs(a[a.type]) }, timeout: spec.timeout,
              })));
              const err = r.error === undefined ? null : new Error(r.error), res = err ? null : makeResponse(r.response);
              if (typeof cb === 'function') { cb(err, res); return; }
              // Settled already (the send is synchronous); .then callbacks run before the script ends.
              return err ? Promise.reject(err) : Promise.resolve(res);
            },
            sql: {
              query(connection, sql, params) {
                return JSON.parse(__pf('sql', String(connection), String(sql), params == null ? null : JSON.stringify(params)));
              },
            },
            visualizer: {
              set(template, data) { __pf('vis', (render ??= defineTemplates())(str(template), data === undefined ? {} : data)); },
              clear() { __pf('vis', null); },
            },
            execution: { setNextRequest },
          };
          globalThis.postman = { setNextRequest };
          const log = level => (...a) => __pf('log', level, a.map(show).join(' '));
          globalThis.console = { log: log('log'), info: log('info'), warn: log('warn'), error: log('error'), debug: log('debug') };
          globalThis.btoa = s => __pf('btoa', s);
          globalThis.atob = s => __pf('atob', s);
        })();
        """;
}
