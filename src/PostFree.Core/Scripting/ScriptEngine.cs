using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Acornima.Ast;
using Jint;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Scripting;

/// <summary>Mutable state shared by the scripts of one request run.</summary>
public sealed class ScriptContext(VariableContext vars, RequestItem request)
{
    public VariableContext Vars { get; } = vars;
    /// <summary>The working clone; pre-request scripts mutate it via <c>pm.request</c>.</summary>
    public RequestItem Request { get; } = request;
    /// <summary>Null during pre-request scripts.</summary>
    public ResponseData? Response { get; set; }
    public List<TestResult> Tests { get; } = [];
    public List<string> Console { get; } = [];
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

        engine.SetValue("__pf_get", new Func<string, string, string?>((scope, key) =>
            scope == "variables" ? vars.Get(key) : Scope(vars, scope).GetValueOrDefault(key)));
        engine.SetValue("__pf_set", new Action<string, string, string>((scope, key, value) => Scope(vars, scope)[key] = value));
        engine.SetValue("__pf_unset", new Action<string, string>((scope, key) => Scope(vars, scope).Remove(key)));
        engine.SetValue("__pf_clear", new Action<string>(scope => Scope(vars, scope).Clear()));
        engine.SetValue("__pf_all", new Func<string, string>(scope => JsonSerializer.Serialize(scope == "variables" ? Merged(vars) : Scope(vars, scope))));
        engine.SetValue("__pf_resolve", new Func<string, string>(vars.Resolve));
        engine.SetValue("__pf_log", new Action<string, string>((level, text) => ctx.Console.Add(level == "log" ? text : $"[{level}] {text}")));
        engine.SetValue("__pf_test", new Action<string, bool, string?>((name, passed, error) => ctx.Tests.Add(new TestResult(name, passed, error))));
        engine.SetValue("__pf_next", new Action<string?>(name => (ctx.HasNextRequest, ctx.NextRequest) = (true, name)));
        engine.SetValue("__pf_send", so.AllowSendRequest
            ? new Func<string, string>(json => Send(json, vars, ct))
            : new Func<string, string>(_ => throw new InvalidOperationException("pm.sendRequest is disabled in Preferences → Scripting.")));
        engine.SetValue("btoa", new Func<string, string>(s => Convert.ToBase64String(Encoding.Latin1.GetBytes(s))));
        engine.SetValue("atob", new Func<string, string>(s => Encoding.Latin1.GetString(Convert.FromBase64String(s))));
        engine.SetValue("__pf_request", ToJson(ctx.Request));
        engine.SetValue("__pf_response", ctx.Response is null ? "null" : JsonSerializer.Serialize(ToDto(ctx.Response), WorkspaceStore.Json));

        try
        {
            engine.Execute(Prelude.Value);
            engine.Execute(Prepare(script, so.StrictMode));
            ApplyJson(ctx.Request, engine.Invoke("__pf_export").AsString());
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

    string Send(string json, VariableContext vars, CancellationToken ct)
    {
        try
        {
            var spec = JsonSerializer.Deserialize<SendDto>(json, WorkspaceStore.Json)!;
            var req = new RequestItem
            {
                Url = spec.Url,
                Method = string.IsNullOrEmpty(spec.Method) ? "GET" : spec.Method,
                Headers = spec.Headers ?? [],
                Body = spec.Body is null ? new() : new() { Mode = BodyMode.Raw, Raw = spec.Body },
            };
            // NOTE: sync over async inside the Jint callback (Jint scripts are synchronous). Task.Run dodges UI
            // sync-context deadlocks; time spent here counts toward the script timeout. Go async via Jint promises if it matters.
            var res = Task.Run(() => http.SendAsync(req, vars, ct), ct).GetAwaiter().GetResult();
            return JsonSerializer.Serialize(new { response = ToDto(res) }, WorkspaceStore.Json);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = ex.Message });
        }
    }

    static ResponseDto ToDto(ResponseData r) => new(r.StatusCode, r.ReasonPhrase,
        [.. r.Headers.Select(h => new KeyValue { Key = h.Key, Value = h.Value })], r.BodyText,
        (long)r.Elapsed.TotalMilliseconds, r.Body.Length);

    static string ToJson(RequestItem r) => JsonSerializer.Serialize(
        new RequestDto(r.Url, r.Method, r.Headers, new BodyDto(r.Body.Mode.ToString().ToLowerInvariant(), r.Body.Raw)), WorkspaceStore.Json);

    static void ApplyJson(RequestItem r, string json)
    {
        var dto = JsonSerializer.Deserialize<RequestDto>(json, WorkspaceStore.Json)!;
        r.Url = dto.Url;
        r.Method = dto.Method;
        r.Headers = dto.Headers ?? [];
        if (Enum.TryParse<BodyMode>(dto.Body?.Mode, ignoreCase: true, out var mode)) r.Body.Mode = mode;
        r.Body.Raw = dto.Body?.Raw;
        if (r.Body.Mode == BodyMode.None && !string.IsNullOrEmpty(r.Body.Raw)) r.Body.Mode = BodyMode.Raw;
    }

    sealed record RequestDto(string Url, string Method, List<KeyValue>? Headers, BodyDto? Body);
    sealed record BodyDto(string? Mode, string? Raw);
    sealed record SendDto(string Url, string? Method, List<KeyValue>? Headers, string? Body);
    sealed record ResponseDto(int Code, string Status, List<KeyValue> Headers, string Body, long ResponseTime, int ResponseSize);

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
          class HeaderList {
            constructor(items) { this._h = items || []; }
            _find(k) { k = String(k).toLowerCase(); return this._h.filter(h => h.enabled !== false && h.key.toLowerCase() === k); }
            get(k) { const f = this._find(k); return f.length ? f[0].value : undefined; }
            has(k) { return this._find(k).length > 0; }
            add(h) { this._h.push(norm(h)); }
            upsert(h) { h = norm(h); const f = this._find(h.key); if (f.length) f[0].value = h.value; else this._h.push(h); }
            remove(k) { k = String(k).toLowerCase(); this._h = this._h.filter(h => h.key.toLowerCase() !== k); }
            all() { return this._h.filter(h => h.enabled !== false); }
            each(fn) { this.all().forEach(fn); }
            count() { return this.all().length; }
            toObject() { const o = {}; this.all().forEach(h => { o[h.key] = h.value; }); return o; }
          }

          const makeResponse = r => ({
            code: r.code, status: r.status, responseTime: r.responseTime, responseSize: r.responseSize,
            headers: new HeaderList(r.headers),
            text: () => r.body,
            json: () => JSON.parse(r.body),
            to: {
              have: {
                status(n) {
                  if (typeof n === 'number' ? r.code !== n : r.status !== n)
                    throw new AssertionError('expected response to have status ' + n + ' but got ' + r.code);
                },
                header(k) {
                  if (!new HeaderList(r.headers).has(k)) throw new AssertionError("expected response to have header '" + k + "'");
                },
              },
              be: {
                get ok() { if (r.code < 200 || r.code > 299) throw new AssertionError('expected response to be 2xx but got ' + r.code); },
              },
            },
          });

          class Scope {
            constructor(name) { this._s = name; }
            get(k) { const v = __pf_get(this._s, String(k)); return v === null ? undefined : v; }
            has(k) { return __pf_get(this._s, String(k)) !== null; }
            set(k, v) { __pf_set(this._s, String(k), str(v)); }
            unset(k) { __pf_unset(this._s, String(k)); }
            clear() { __pf_clear(this._s); }
            toObject() { return JSON.parse(__pf_all(this._s)); }
            replaceIn(t) { return __pf_resolve(str(t)); }
          }

          const rq = JSON.parse(__pf_request), rs = JSON.parse(__pf_response);
          const request = { url: rq.url, method: rq.method, headers: new HeaderList(rq.headers), body: rq.body || {} };
          globalThis.__pf_export = () => JSON.stringify({
            url: String(request.url), method: String(request.method).toUpperCase(), headers: request.headers._h,
            body: { mode: request.body.mode, raw: request.body.raw == null ? null : str(request.body.raw) },
          });

          const setNextRequest = n => __pf_next(n == null ? null : String(n));
          globalThis.pm = {
            variables: new Scope('variables'),
            environment: new Scope('environment'),
            collectionVariables: new Scope('collectionVariables'),
            globals: new Scope('globals'),
            iterationData: new Scope('iterationData'),
            request,
            response: rs === null ? undefined : makeResponse(rs),
            test(name, fn) {
              try { fn(); __pf_test(String(name), true, null); }
              catch (e) { __pf_test(String(name), false, e && e.message !== undefined ? String(e.message) : String(e)); }
            },
            expect: v => new (assertionClass ??= defineAssertion())(v),
            sendRequest(req, cb) {
              const spec = typeof req === 'string' ? { url: req } : req;
              let hs = spec.header || spec.headers || [];
              if (hs instanceof HeaderList) hs = hs.all();
              else if (!Array.isArray(hs)) hs = Object.keys(hs).map(k => ({ key: k, value: hs[k] }));
              const body = spec.body == null ? null : typeof spec.body === 'string' ? spec.body
                : spec.body.raw != null ? str(spec.body.raw) : JSON.stringify(spec.body);
              const r = JSON.parse(__pf_send(JSON.stringify({ url: String(spec.url), method: spec.method || 'GET', headers: hs.map(norm), body })));
              if (typeof cb !== 'function') return;
              if (r.error !== undefined) cb(new Error(r.error), null); else cb(null, makeResponse(r.response));
            },
            execution: { setNextRequest },
          };
          globalThis.postman = { setNextRequest };
          const log = level => (...a) => __pf_log(level, a.map(show).join(' '));
          globalThis.console = { log: log('log'), info: log('info'), warn: log('warn'), error: log('error'), debug: log('debug') };
        })();
        """;
}
