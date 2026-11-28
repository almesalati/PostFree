using System.Collections.Concurrent;
using System.Text.Json;
using Acornima.Ast;
using Jint;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Interop;
using PostFree.Core.Tools;

namespace PostFree.Core.Scripting;

/// <summary>
/// The script libraries: <c>require('crypto-js' | 'lodash' | 'moment' | 'uuid')</c>, the workspace's library scripts (<c>require('scripts/…')</c>), the <c>CryptoJS</c> and <c>_</c> globals and
/// <c>pf.crypto</c>. The prelude is untouched: these names are defined (<see cref="Install"/>) only when the script text mentions them
/// (<see cref="Mentioned"/>), and each library is parsed once per process and run in an engine only when the script first reaches it.
/// Cryptography runs in .NET (<see cref="PostFree.Core.Tools"/>) through one dispatcher, <c>__pf_tool(op, ...args)</c>; binary arguments
/// travel as (text, encoding) pairs.
/// </summary>
static class ScriptLibraries
{
    static readonly ConcurrentDictionary<string, Prepared<Script>> Parsed = new();
    static readonly Lazy<Prepared<Script>> Globals = new(() => Engine.PrepareScript(GlobalsJs, "libraries"));

    /// <summary>Whether <paramref name="script"/> may reach a library: it names require, CryptoJS, pf.crypto or a standalone <c>_</c>.
    /// Scripts that don't skip <see cref="Install"/> entirely.</summary>
    // NOTE: a text check, so a name built at run time (globalThis['Crypto' + 'JS']) isn't seen. Fine for real scripts.
    public static bool Mentioned(string script)
    {
        if (script.Contains("require", StringComparison.Ordinal) || script.Contains("rypto", StringComparison.Ordinal)
            || script.Contains(".tools", StringComparison.Ordinal)) return true;
        for (var i = script.IndexOf('_', StringComparison.Ordinal); i >= 0; i = script.IndexOf('_', i + 1))
            if ((i == 0 || !IsIdent(script[i - 1])) && (i + 1 == script.Length || !IsIdent(script[i + 1]))) return true;
        return false;
    }

    static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    /// <summary>Defines <c>require</c>, the lazy <c>CryptoJS</c> and <c>_</c> globals and <c>__pf_lib</c> in <paramref name="engine"/>.
    /// <paramref name="workspaceRoot"/>: where <c>require('scripts/…')</c> finds the workspace's script library (none: not available).</summary>
    public static void Install(Engine engine, string? workspaceRoot = null)
    {
        engine.SetValue("__pf_lib", new ClrFunction(engine, "__pf_lib", (_, a) => Load(engine, a.Length > 0 ? a[0].ToString() : "")));
        engine.SetValue("__pf_script", new ClrFunction(engine, "__pf_script", (_, a) =>
            new JsString(LibraryScript(workspaceRoot, a.Length > 0 ? a[0].ToString() : "", a.Length > 1 ? a[1].ToString() : ""))));
        engine.Execute(Globals.Value);
    }

    /// <summary>
    /// <c>__pf_script(spec, fromDir)</c>: a module of the workspace's script library as "path\ncode". <paramref name="spec"/> is
    /// <c>scripts/auth/login</c> (from the library's root) or, inside a library module, <c>./x</c> / <c>../x</c> (from its folder,
    /// <paramref name="from"/>); <c>.js</c> may be left out. The file must be inside scripts/ (links included, as for uploads).
    /// </summary>
    static string LibraryScript(string? workspaceRoot, string spec, string from)
    {
        if (workspaceRoot is null) throw new InvalidOperationException($"require: '{spec}': library scripts load only in a workspace open in the app");
        var relative = spec.StartsWith(Storage.WorkspaceStore.ScriptsDir + "/", StringComparison.Ordinal) ? spec[(Storage.WorkspaceStore.ScriptsDir.Length + 1)..]
            : from.Length > 0 ? from + "/" + spec : spec;
        List<string> parts = [];
        foreach (var part in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part != "..") parts.Add(part);
            else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            else throw new InvalidOperationException($"require: '{spec}' leaves the script library (scripts/)");
        }
        var path = string.Join('/', parts);
        if (path.EndsWith(Storage.WorkspaceStore.SqlScriptExt, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"require: '{spec}' is a SQL script; require loads JavaScript (.js) modules");
        if (!path.EndsWith(Storage.WorkspaceStore.JsScriptExt, StringComparison.OrdinalIgnoreCase)) path += Storage.WorkspaceStore.JsScriptExt;
        var full = Path.GetFullPath(Path.Combine(workspaceRoot, Storage.WorkspaceStore.ScriptsDir, path));
        if (!File.Exists(full)) throw new InvalidOperationException($"require: '{spec}' not found: there is no scripts/{path}");
        var real = ScriptFiles.Resolve(full, workspaceRoot, allowOutside: false, "require");
        var library = Path.GetFullPath(Path.Combine(workspaceRoot, Storage.WorkspaceStore.ScriptsDir)) + Path.DirectorySeparatorChar;
        if (!real.StartsWith(library, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"require: '{spec}' leads outside the script library (scripts/)");
        return path + "\n" + File.ReadAllText(real);
    }

    const string GlobalsJs = """
        (() => {
          const modules = {}, scripts = {}, available = ['atob', 'btoa', 'crypto-js', 'lodash', 'moment', 'uuid'];
          const isPath = n => n.startsWith('scripts/') || n.startsWith('./') || n.startsWith('../');
          // A library module runs once per script run, CommonJS style: module.exports, exports and a require relative to its folder.
          const load = (spec, from) => {
            const found = __pf_script(spec, from), cut = found.indexOf('\n'), path = found.slice(0, cut);
            if (scripts[path]) return scripts[path].exports;
            const module = { exports: {} }, slash = path.lastIndexOf('/'), dir = slash > 0 ? path.slice(0, slash) : '';
            scripts[path] = module;
            const local = n => { n = String(n); return isPath(n) ? load(n, n.startsWith('scripts/') ? '' : dir) : req(n); };
            new Function('module', 'exports', 'require', found.slice(cut + 1))(module, module.exports, local);
            return module.exports;
          };
          const req = name => {
            name = String(name);
            if (name === 'atob' || name === 'btoa') return globalThis[name];
            if (isPath(name)) return load(name, '');
            if (!available.includes(name)) throw new Error("require: '" + name + "' isn't available; available: " + available.join(', ') + ", or a library script as 'scripts/<path>'");
            return modules[name] ??= __pf_lib(name);
          };
          globalThis.require = req;
          // As in Postman, CryptoJS and lodash (_) are globals too; assigning one (var _ = ...) replaces it.
          const lazy = (g, mod) => Object.defineProperty(globalThis, g, { configurable: true, get: () => req(mod),
            set(v) { Object.defineProperty(globalThis, g, { value: v, writable: true, configurable: true }); } });
          lazy('CryptoJS', 'crypto-js');
          lazy('_', 'lodash');
          let crypto;
          Object.defineProperty(pf, 'crypto', { configurable: true, enumerable: true, get: () => crypto ??= __pf_lib('pf.crypto') });
          let tools;
          Object.defineProperty(pf, 'tools', { configurable: true, enumerable: true, get: () => tools ??= __pf_lib('pf.tools') });
        })()
        """;

    // NOTE: the library runs through a nested Engine.Evaluate from inside the host call. Jint restarts the script's time limit there
    // (at most once per library per run) and may run settled promise callbacks early. Pre-load libraries before the user script if that matters.
    public static JsValue Load(Engine engine, string name)
    {
        var source = name switch
        {
            "crypto-js" => CryptoJs,
            "lodash" => Lodash,
            "moment" => Moment,
            "uuid" => Uuid,
            "pf.crypto" => PfCrypto,
            "pf.tools" => PfTools,
            _ => throw new ArgumentException($"Unknown library '{name}'."),
        };
        if (name == "pf.tools" && engine.GetValue("__pf_devtool").IsUndefined())
            engine.SetValue("__pf_devtool", new ClrFunction(engine, "__pf_devtool", RunDevTool));
        if (engine.GetValue("__pf_tool").IsUndefined()) engine.SetValue("__pf_tool", new ClrFunction(engine, "__pf_tool", Tool));
        return engine.Evaluate(Parsed.GetOrAdd(name, static (n, s) => Engine.PrepareScript(s, n), source));
    }

    /// <summary>Tools scripts may run: the live (offline, quick) ones. Network tools, key generation and password hashing are
    /// left out: they block the script for long, and a server monitor must not probe networks from the server.</summary>
    static readonly Lazy<Dictionary<string, Tools.DevTool>> ScriptTools = new(() =>
        Tools.ToolCatalog.All.Where(t => t.Live).ToDictionary(t => t.Id, StringComparer.Ordinal));

    /// <summary><c>__pf_devtool(id, input, optionsJson)</c> → JSON <c>{ output, fields, error }</c>; <c>__pf_devtool('', '', 'list')</c> → the tools.</summary>
    static JsValue RunDevTool(JsValue thisObj, JsValue[] a)
    {
        string S(int i) => i < a.Length && !a[i].IsNull() && !a[i].IsUndefined() ? TypeConverter.ToString(a[i]) : "";
        if (S(0) == "#totp") return new JsString(Otp.Current(S(1)));
        if (S(0).Length == 0)
            return new JsString(JsonSerializer.Serialize(ScriptTools.Value.Values.Select(t => new Dictionary<string, string>
                { ["id"] = t.Id, ["name"] = t.Name, ["category"] = t.Category, ["description"] = t.Description })));
        if (S(0) == "#options")
            return new JsString(ScriptTools.Value.TryGetValue(S(1), out var described)
                ? JsonSerializer.Serialize(described.Options.Select(o => new Dictionary<string, object?>
                {
                    ["key"] = o.Key, ["label"] = o.Label, ["kind"] = o.Kind.ToString().ToLowerInvariant(), ["default"] = o.Default, ["choices"] = o.Choices,
                }))
                : "null");
        if (!ScriptTools.Value.TryGetValue(S(0), out var tool))
            throw new ArgumentException($"pf.tools: no tool '{S(0)}' (pf.tools.list() names them; network tools aren't available to scripts).");
        var values = Tools.ToolCatalog.Defaults(tool);
        if (S(2) is { Length: > 2 } json)
            foreach (var p in JsonDocument.Parse(json).RootElement.EnumerateObject())
                values[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ValueKind switch
                {
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => p.Value.GetRawText(),
                };
        // Live tools are synchronous underneath (DevTool.Sync): the task is already complete.
        var r = tool.Run(S(1), new Tools.ToolArgs(values), CancellationToken.None).GetAwaiter().GetResult();
        return new JsString(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["output"] = r.Output,
            ["fields"] = r.Fields?.ToDictionary(f => f.Key, f => f.Value),
            ["error"] = r.Error,
        }));
    }

    const string PfTools = """
        (() => {
          const result = (id, input, options) => JSON.parse(__pf_devtool(String(id), input == null ? '' : String(input), JSON.stringify(options || {})));
          const run = (id, input, options) => {
            const r = result(id, input, options);
            if (r.error != null) throw new Error(id + ': ' + r.error);
            return r.output;
          };
          const list = () => JSON.parse(__pf_devtool('', '', 'list'));
          const json = v => typeof v === 'string' ? v : JSON.stringify(v);
          const code = (id, encode) => (text, decode) => run(id, text, { mode: decode ? 'Decode' : encode });
          return {
            run, result, list,
            options: id => JSON.parse(__pf_devtool('#options', String(id), '')),
            find: query => {
              const q = String(query).toLowerCase();
              return list().filter(t => (t.id + ' ' + t.name + ' ' + t.category + ' ' + t.description).toLowerCase().includes(q));
            },
            totp: secret => __pf_devtool('#totp', String(secret), ''),
            base64: code('enc-base64', 'Encode'),
            hex: code('enc-hex', 'Encode'),
            html: code('enc-html', 'Encode'),
            url: (text, decode) => run('enc-url', text, { mode: decode ? 'Decode' : 'Encode component' }),
            gzip: (text, options) => run('bytes-compress', text, options),
            gunzip: (base64, options) => run('bytes-decompress', base64, options),
            timestamp: text => result('data-timestamp', text == null ? '' : text).fields,
            formatJson: (value, options) => run('data-json-format', json(value), { mode: 'Pretty', ...options }),
            minifyJson: value => run('data-json-format', json(value), { mode: 'Minify' }),
            jsonPath: (value, path) => JSON.parse(run('data-jsonpath', json(value), { path: String(path) })),
            jsonToYaml: value => run('data-json-yaml', json(value)),
            yamlToJson: text => JSON.parse(run('data-yaml-json', text)),
            csvToJson: (text, options) => JSON.parse(run('data-csv-json', text, options)),
            jsonToCsv: (value, options) => run('data-json-csv', json(value), options),
            xmlToJson: text => JSON.parse(run('data-xml-json', text)),
            jsonToXml: value => run('data-json-xml', json(value)),
            case: (text, to) => run('text-case', text, { case: String(to) }),
          };
        })()
        """;

    static JsValue Tool(JsValue thisObj, JsValue[] a)
    {
        string S(int i) => i < a.Length && !a[i].IsNull() && !a[i].IsUndefined() ? TypeConverter.ToString(a[i]) : "";
        byte[] B(int i) => Bytes.Parse(S(i), Format(S(i + 1)));
        int I(int i) => i < a.Length ? (int)TypeConverter.ToNumber(a[i]) : 0;
        bool Z(int i) => i < a.Length && TypeConverter.ToBoolean(a[i]);
        DigestKind H(int i) => Digests.Parse(S(i));
        JsValue Out(byte[] bytes, int i) => new JsString(Bytes.Format(bytes, Format(S(i))));
        JsValue Bool(bool b) => b ? JsBoolean.True : JsBoolean.False;

        switch (S(0))
        {
            case "conv": return Out(B(1), 3);
            case "random": return new JsString(Ids.RandomBytes(I(1), Format(S(2))));
            case "uuid": return new JsString(I(1) == 7 ? Ids.UuidV7() : Ids.UuidV4());
            case "hash": return Out(Digests.Hash(H(1), B(2)), 4);
            case "hmac": return Out(Digests.Hmac(H(1), B(2), B(4)), 6);
            case "pbkdf2": return Out(Ciphers.Pbkdf2(B(2), B(4), I(6), I(7), H(1)), 8);
            case "evp":
                var (key, iv) = Ciphers.EvpBytesToKey(B(1), B(3), I(5), I(6));
                return new JsString(Convert.ToHexStringLower([.. key, .. iv]));
            case "aes":
                var mode = S(2) switch { "ecb" => AesMode.Ecb, "ctr" => AesMode.Ctr, _ => AesMode.Cbc };
                return Out(Z(1) ? Ciphers.AesEncrypt(mode, B(3), B(7), B(5), Z(9)) : Ciphers.AesDecrypt(mode, B(3), B(7), B(5), Z(9)), 10);
            case "gcm":
                return Out(Z(1) ? Ciphers.AesGcmEncrypt(B(2), B(4), B(6), B(8)) : Ciphers.AesGcmDecrypt(B(2), B(4), B(8)), 10);
            case "rsaEncrypt": return Out(RsaTools.Encrypt(S(1), B(2), RsaPad(S(4))), 5);
            case "rsaDecrypt": return Out(RsaTools.Decrypt(S(1), B(2), RsaPad(S(4))), 5);
            case "rsaSign": return Out(RsaTools.Sign(S(1), B(2), H(4), Z(5)), 6);
            case "rsaVerify": return Bool(RsaTools.Verify(S(1), B(2), B(4), H(6), Z(7)));
            case "ecSign": return Out(RsaTools.SignEc(S(1), B(2), S(4).Length == 0 ? null : H(4)), 5);
            case "ecVerify": return Bool(RsaTools.VerifyEc(S(1), B(2), B(4), S(6).Length == 0 ? null : H(6)));
            case "jwtSign": return new JsString(JwtTools.Sign(S(1), S(2), S(3), S(4), Format(S(5))));
            case "jwtVerify": return Bool(JwtTools.Verify(S(1), S(2), Format(S(3))) == JwtVerification.Valid);
            case "jwtDecode":
                var info = JwtTools.Decode(S(1));
                return new JsString(JsonSerializer.Serialize(new Dictionary<string, string>
                    { ["header"] = info.HeaderJson, ["payload"] = info.PayloadJson, ["signature"] = info.Signature }));
            default: throw new ArgumentException($"Unknown operation '{S(0)}'.");
        }
    }

    /// <summary>'hex' (also the default), 'base64', 'base64url', 'utf8'.</summary>
    static ByteFormat Format(string name) => name.ToLowerInvariant() switch
    {
        "" or "hex" => ByteFormat.Hex,
        "base64" => ByteFormat.Base64,
        "base64url" => ByteFormat.Base64Url,
        "utf8" or "utf-8" => ByteFormat.Utf8,
        _ => throw new ArgumentException($"Unknown encoding '{name}'; use 'hex', 'base64', 'base64url' or 'utf8'."),
    };

    static RsaPadding RsaPad(string name) => name.Replace("-", "").ToLowerInvariant() switch
    {
        "" or "oaepsha256" or "oaep256" => RsaPadding.OaepSha256,
        "oaep" or "oaepsha1" => RsaPadding.OaepSha1,
        "pkcs1" or "pkcs1v15" => RsaPadding.Pkcs1,
        _ => throw new ArgumentException($"Unknown RSA padding '{name}'; use 'oaep-sha256', 'oaep-sha1' or 'pkcs1'."),
    };

    // NOTE: a CryptoJS subset: WordArray, enc (Hex, Base64, Base64url, Utf8, Latin1, Utf16/BE/LE), MD5, SHA1/256/384/512, Hmac*, PBKDF2
    // (crypto-js 4.2 defaults: SHA-256, 250000 iterations), AES (CBC, ECB, CTR; Pkcs7, NoPadding; OpenSSL and Hex formats). Missing:
    // SHA224, SHA3 (CryptoJS's is pre-standard Keccak), RIPEMD160, progressive hashing (algo.X.create().update()), EvpKDF, DES/TripleDES,
    // Rabbit, RC4, CFB/OFB modes and the other paddings. Add them when scripts need them.
    const string CryptoJs = """
        (() => {
          const T = __pf_tool;
          const hexOf = wa => {
            const w = wa.words;
            let s = '';
            for (let i = 0; i < wa.sigBytes; i++) { const b = (w[i >>> 2] >>> (24 - (i % 4) * 8)) & 0xff; s += (b < 16 ? '0' : '') + b.toString(16); }
            return s;
          };
          const fromHex = h => {
            const w = [];
            for (let i = 0; i < h.length; i += 2) w[i >>> 3] |= parseInt(h.substr(i, 2), 16) << (24 - (i % 8) * 4);
            return new WordArray(w, h.length / 2);
          };
          class WordArray {
            constructor(words, sigBytes) { this.words = words || []; this.sigBytes = sigBytes !== undefined ? sigBytes : this.words.length * 4; }
            static create(v, sigBytes) {
              if (v instanceof ArrayBuffer) v = new Uint8Array(v);
              if (v instanceof Uint8Array) return fromHex(Array.from(v, b => (b < 16 ? '0' : '') + b.toString(16)).join(''));
              return new WordArray(v, sigBytes);
            }
            static random(n) { return fromHex(T('random', n, 'hex')); }
            toString(encoder) { return (encoder || Hex).stringify(this); }
            concat(wa) {
              const w = this.words, t = wa.words, s = this.sigBytes, n = wa.sigBytes;
              this.clamp();
              if (s % 4) for (let i = 0; i < n; i++) w[(s + i) >>> 2] |= ((t[i >>> 2] >>> (24 - (i % 4) * 8)) & 0xff) << (24 - ((s + i) % 4) * 8);
              else for (let j = 0; j < n; j += 4) w[(s + j) >>> 2] = t[j >>> 2];
              this.sigBytes += n;
              return this;
            }
            clamp() { const w = this.words, s = this.sigBytes; w[s >>> 2] &= 0xffffffff << (32 - (s % 4) * 8); w.length = Math.ceil(s / 4); return this; }
            clone() { return new WordArray(this.words.slice(0), this.sigBytes); }
          }
          const via = f => ({ stringify: wa => T('conv', hexOf(wa), 'hex', f), parse: s => fromHex(T('conv', String(s), f, 'hex')) });
          const Hex = { stringify: hexOf, parse: h => fromHex(String(h)) };
          const Base64 = via('base64'), Utf8 = via('utf8');
          const Base64url = { stringify: (wa, safe) => T('conv', hexOf(wa), 'hex', safe === false ? 'base64' : 'base64url'), parse: s => fromHex(T('conv', String(s), 'base64url', 'hex')) };
          const Latin1 = {
            stringify: wa => { let s = ''; for (let i = 0; i < wa.sigBytes; i++) s += String.fromCharCode((wa.words[i >>> 2] >>> (24 - (i % 4) * 8)) & 0xff); return s; },
            parse: s => { const w = []; for (let i = 0; i < s.length; i++) w[i >>> 2] |= (s.charCodeAt(i) & 0xff) << (24 - (i % 4) * 8); return new WordArray(w, s.length); },
          };
          const swap = x => ((x << 8) & 0xff00ff00) | ((x >>> 8) & 0x00ff00ff);
          const utf16 = le => ({
            stringify: wa => {
              let s = '';
              for (let i = 0; i < wa.sigBytes; i += 2) { const c = (wa.words[i >>> 2] >>> (16 - (i % 4) * 8)) & 0xffff; s += String.fromCharCode(le ? swap(c) : c); }
              return s;
            },
            parse: s => {
              const w = [];
              for (let i = 0; i < s.length; i++) { const c = s.charCodeAt(i) << (16 - (i % 2) * 16); w[i >>> 1] |= le ? swap(c) : c; }
              return new WordArray(w, s.length * 2);
            },
          });
          const Utf16 = utf16(false);
          // Strings are UTF-8 text, as in CryptoJS; a WordArray goes as hex.
          const arg = v => typeof v === 'string' ? [v, 'utf8'] : [hexOf(v), 'hex'];
          const data = v => typeof v === 'string' ? Utf8.parse(v) : v;
          const hasher = alg => { const f = m => fromHex(T('hash', alg, ...arg(m), 'hex')); f._alg = alg; return f; };
          const hmac = alg => (m, k) => fromHex(T('hmac', alg, ...arg(k), ...arg(m), 'hex'));
          const algo = {};
          for (const a of ['MD5', 'SHA1', 'SHA256', 'SHA384', 'SHA512']) algo[a] = { _alg: a.toLowerCase() };

          class CipherParams {
            constructor(o) { Object.assign(this, o); }
            toString(formatter) { return (formatter || this.formatter || OpenSSL).stringify(this); }
          }
          const OpenSSL = {
            stringify: p => (p.salt ? new WordArray([0x53616c74, 0x65645f5f]).concat(p.salt).concat(p.ciphertext) : p.ciphertext).toString(Base64),
            parse: s => {
              const ct = Base64.parse(s);
              let salt;
              if (ct.words[0] === 0x53616c74 && ct.words[1] === 0x65645f5f) { salt = new WordArray(ct.words.slice(2, 4)); ct.words.splice(0, 4); ct.sigBytes -= 16; }
              return new CipherParams({ ciphertext: ct, salt });
            },
          };
          const HexFormat = { stringify: p => p.ciphertext.toString(Hex), parse: s => new CipherParams({ ciphertext: Hex.parse(s) }) };
          const mode = { CBC: { _m: 'cbc' }, ECB: { _m: 'ecb' }, CTR: { _m: 'ctr' } };
          const pad = { Pkcs7: { _p: true }, NoPadding: { _p: false } };
          const run = (enc, d, key, iv, cfg) => {
            const m = (cfg.mode || mode.CBC)._m;
            if (m === undefined) throw new Error('AES: unsupported mode; use CryptoJS.mode.CBC, ECB or CTR');
            if (m !== 'ecb' && !iv) throw new Error('AES: ' + m.toUpperCase() + ' mode needs an iv (cfg.iv)');
            return fromHex(T('aes', enc, m, hexOf(key), 'hex', m === 'ecb' ? '' : hexOf(iv), 'hex', hexOf(d), 'hex', (cfg.padding || pad.Pkcs7)._p !== false, 'hex'));
          };
          // A passphrase derives key and IV with OpenSSL's EVP_BytesToKey (MD5) from an 8-byte salt.
          const derive = (pass, salt) => {
            const kv = fromHex(T('evp', ...arg(pass), hexOf(salt), 'hex', 32, 16));
            return [new WordArray(kv.words.slice(0, 8), 32), new WordArray(kv.words.slice(8, 12), 16)];
          };
          const AES = {
            encrypt(message, key, cfg) {
              cfg = cfg || {};
              const info = { mode: cfg.mode || mode.CBC, padding: cfg.padding || pad.Pkcs7, formatter: cfg.format || OpenSSL, blockSize: 4 };
              if (typeof key === 'string') {
                const salt = cfg.salt ? data(cfg.salt) : WordArray.random(8), [k, iv] = derive(key, salt);
                return new CipherParams({ ...info, ciphertext: run(true, data(message), k, iv, cfg), key: k, iv, salt, algorithm: AES });
              }
              return new CipherParams({ ...info, ciphertext: run(true, data(message), key, cfg.iv, cfg), key, iv: cfg.iv, algorithm: AES });
            },
            decrypt(ciphertext, key, cfg) {
              cfg = cfg || {};
              const p = typeof ciphertext === 'string' ? (cfg.format || OpenSSL).parse(ciphertext) : ciphertext;
              if (typeof key !== 'string') return run(false, p.ciphertext, key, cfg.iv, cfg);
              if (!p.salt) throw new Error('AES.decrypt: a passphrase needs OpenSSL-format ciphertext with a salt (Base64 starting U2FsdGVkX1)');
              const [k, iv] = derive(key, p.salt);
              try { return run(false, p.ciphertext, k, iv, cfg); }
              catch (e) { throw new Error('AES.decrypt: wrong passphrase or damaged data (' + e.message + ')'); }
            },
          };
          const PBKDF2 = (password, salt, cfg) => {
            cfg = cfg || {};
            const alg = cfg.hasher && cfg.hasher._alg || 'sha256', bytes = Math.round((cfg.keySize || 4) * 4);
            return fromHex(T('pbkdf2', alg, ...arg(password), ...arg(salt), cfg.iterations || 250000, bytes, 'hex'));
          };
          return {
            lib: { WordArray, CipherParams: { create: o => new CipherParams(o) } },
            enc: { Hex, Base64, Base64url, Utf8, Latin1, Utf16, Utf16BE: Utf16, Utf16LE: utf16(true) },
            algo, mode, pad, format: { OpenSSL, Hex: HexFormat },
            MD5: hasher('md5'), SHA1: hasher('sha1'), SHA256: hasher('sha256'), SHA384: hasher('sha384'), SHA512: hasher('sha512'),
            HmacMD5: hmac('md5'), HmacSHA1: hmac('sha1'), HmacSHA256: hmac('sha256'), HmacSHA384: hmac('sha384'), HmacSHA512: hmac('sha512'),
            PBKDF2, AES,
          };
        })()
        """;

    const string PfCrypto = """
        (() => {
          const T = __pf_tool;
          const hexBytes = a => Array.from(a, b => ((b & 255) < 16 ? '0' : '') + (b & 255).toString(16)).join('');
          const tagged = v => ['hex', 'base64', 'base64url', 'utf8'].find(k => typeof v[k] === 'string');
          // Binary input: a string (UTF-8 text), { hex | base64 | base64url | utf8: text }, a CryptoJS WordArray, a Uint8Array or byte array.
          const bin = v => v == null ? ['', 'hex']
            : typeof v === 'string' ? [v, 'utf8']
            : typeof v.sigBytes === 'number' && Array.isArray(v.words) ? [v.toString(), 'hex']
            : v instanceof Uint8Array || Array.isArray(v) ? [hexBytes(v), 'hex']
            : v instanceof ArrayBuffer ? [hexBytes(new Uint8Array(v)), 'hex']
            : typeof v === 'object' && tagged(v) ? [v[tagged(v)], tagged(v)]
            : [String(v), 'utf8'];
          const enc = (e, d) => e == null ? d : String(e);
          const json = s => { try { return JSON.parse(s); } catch (e) { return s; } };
          return {
            hash: (alg, data, e) => T('hash', String(alg), ...bin(data), enc(e, 'hex')),
            hmac: (alg, key, data, e) => T('hmac', String(alg), ...bin(key), ...bin(data), enc(e, 'hex')),
            randomBytes: (n, e) => T('random', n, enc(e, 'hex')),
            uuid: v => T('uuid', Number(v) === 7 ? 7 : 4),
            aesGcmEncrypt: (key, plaintext, o = {}) => T('gcm', true, ...bin(key), ...bin(plaintext), ...bin(o.iv), ...bin(o.aad), enc(o.enc, 'base64')),
            aesGcmDecrypt: (key, data, o = {}) => T('gcm', false, ...bin(key), String(data), enc(o.enc, 'base64'), '', 'hex', ...bin(o.aad), enc(o.output, 'utf8')),
            rsaEncrypt: (pem, data, o = {}) => T('rsaEncrypt', String(pem), ...bin(data), enc(o.padding, 'oaep-sha256'), enc(o.enc, 'base64')),
            rsaDecrypt: (pem, data, o = {}) => T('rsaDecrypt', String(pem), String(data), enc(o.enc, 'base64'), enc(o.padding, 'oaep-sha256'), enc(o.output, 'utf8')),
            rsaSign: (pem, data, o = {}) => T('rsaSign', String(pem), ...bin(data), enc(o.hash, 'sha256'), !!o.pss, enc(o.enc, 'base64')),
            rsaVerify: (pem, data, sig, o = {}) => T('rsaVerify', String(pem), ...bin(data), String(sig), enc(o.enc, 'base64'), enc(o.hash, 'sha256'), !!o.pss),
            ecSign: (pem, data, o = {}) => T('ecSign', String(pem), ...bin(data), enc(o.hash, ''), enc(o.enc, 'base64')),
            ecVerify: (pem, data, sig, o = {}) => T('ecVerify', String(pem), ...bin(data), String(sig), enc(o.enc, 'base64'), enc(o.hash, '')),
            jwt: {
              sign: (payload, key, o = {}) => T('jwtSign', enc(o.alg || o.algorithm, 'HS256'),
                o.header == null ? '' : typeof o.header === 'string' ? o.header : JSON.stringify(o.header),
                typeof payload === 'string' ? payload : JSON.stringify(payload), ...bin(key)),
              decode: token => { const d = JSON.parse(T('jwtDecode', String(token))); return { header: JSON.parse(d.header), payload: json(d.payload), signature: d.signature }; },
              verify: (token, key) => T('jwtVerify', String(token), ...bin(key)),
            },
          };
        })()
        """;

    const string Uuid = """
        (() => {
          const re = /^(?:[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}|0{8}-0{4}-0{4}-0{4}-0{12}|f{8}-f{4}-f{4}-f{4}-f{12})$/i;
          const validate = s => typeof s === 'string' && re.test(s);
          const v4 = () => __pf_tool('uuid', 4);
          // Callable, as the old uuid module Postman shipped: uuid() is v4.
          return Object.assign(() => v4(), {
            v4, v7: () => __pf_tool('uuid', 7), validate,
            version: s => { if (!validate(s)) throw new TypeError('Invalid UUID'); return parseInt(s[14], 16); },
            NIL: '00000000-0000-0000-0000-000000000000', MAX: 'ffffffff-ffff-ffff-ffff-ffffffffffff',
          });
        })()
        """;

    // NOTE: a lodash 4 subset (the functions below); no chaining (_(x).map().value(), _.chain), no debounce/throttle, and iteratee shorthands
    // compare arrays in matches() deeply rather than as subsets. Circular structures in cloneDeep/isEqual hit the recursion limit.
    const string Lodash = """
        (() => {
          const own = (o, k) => Object.prototype.hasOwnProperty.call(o, k);
          const isObj = v => v !== null && (typeof v === 'object' || typeof v === 'function');
          const isPlain = v => v !== null && typeof v === 'object' && [Object.prototype, null].includes(Object.getPrototypeOf(v));
          const toPath = p => Array.isArray(p) ? p.map(String)
            : String(p).replace(/\[(?:(['"])(.*?)\1|([^\]]*))\]/g, (m, q, s, i) => '.' + (q ? s : i)).split('.').filter(k => k !== '');
          const path = (o, p) => !Array.isArray(p) && o != null && String(p) in Object(o) ? [String(p)] : toPath(p);
          const get = (o, p, d) => {
            let v = o;
            for (const k of path(o, p)) { if (v == null) return d; v = v[k]; }
            return v === undefined ? d : v;
          };
          const has = (o, p) => {
            const ks = path(o, p);
            let v = o;
            for (const k of ks) { if (v == null || !own(Object(v), k)) return false; v = v[k]; }
            return ks.length > 0;
          };
          const set = (o, p, val) => {
            if (!isObj(o)) return o;
            const ks = toPath(p);
            let v = o;
            ks.forEach((k, i) => {
              if (i === ks.length - 1) v[k] = val;
              else { if (!isObj(v[k])) v[k] = /^\d+$/.test(ks[i + 1]) ? [] : {}; v = v[k]; }
            });
            return o;
          };
          const unset = (o, p) => { const ks = toPath(p), parent = ks.length > 1 ? get(o, ks.slice(0, -1)) : o; if (isObj(parent)) delete parent[ks[ks.length - 1]]; };
          const isEqual = (a, b) => {
            if (a === b || (a !== a && b !== b)) return true;
            if (!isObj(a) || !isObj(b) || Object.getPrototypeOf(a) !== Object.getPrototypeOf(b)) return false;
            if (a instanceof Date) return a.getTime() === b.getTime();
            if (a instanceof RegExp) return String(a) === String(b);
            if (a instanceof Map || a instanceof Set) return isEqual([...a], [...b]);
            if (Array.isArray(a)) return a.length === b.length && a.every((v, i) => isEqual(v, b[i]));
            const ka = Object.keys(a);
            return ka.length === Object.keys(b).length && ka.every(k => own(b, k) && isEqual(a[k], b[k]));
          };
          const isMatch = (o, src) => o != null && Object.keys(src).every(k => isPlain(src[k]) ? isMatch(o[k], src[k]) : isEqual(o[k], src[k]));
          const iteratee = f => f == null ? (x => x) : typeof f === 'function' ? f
            : Array.isArray(f) ? (o => isEqual(get(o, f[0]), f[1]))
            : typeof f === 'object' ? (o => isMatch(o, f))
            : (o => get(o, f));
          const entries = c => c == null ? [] : Array.isArray(c) || typeof c === 'string' ? Array.from(c, (v, i) => [v, i]) : Object.keys(c).map(k => [c[k], k]);
          const values = o => o == null ? [] : Object.values(Object(o));
          const cmp = (a, b) => a === b ? 0 : a === undefined ? 1 : b === undefined ? -1 : a === null ? 1 : b === null ? -1 : a < b ? -1 : a > b ? 1 : 0;
          const orderBy = (c, fs, orders) => {
            fs = (Array.isArray(fs) ? fs : [fs]).map(iteratee);
            orders = Array.isArray(orders) ? orders : [orders];
            return entries(c).map(([v], i) => ({ v, i, k: fs.map(f => f(v)) })).sort((x, y) => {
              for (let j = 0; j < fs.length; j++) {
                const r = cmp(x.k[j], y.k[j]);
                if (r) return String(orders[j]).toLowerCase() === 'desc' ? -r : r;
              }
              return x.i - y.i;
            }).map(e => e.v);
          };
          const group = (c, f, add) => { f = iteratee(f); const r = {}; entries(c).forEach(([v]) => add(r, String(f(v)), v)); return r; };
          const cloneDeep = v => !isObj(v) || typeof v === 'function' ? v
            : v instanceof Date ? new Date(v.getTime()) : v instanceof RegExp ? new RegExp(v.source, v.flags)
            : Array.isArray(v) ? v.map(cloneDeep)
            : v instanceof Map ? new Map([...v].map(([k, x]) => [k, cloneDeep(x)])) : v instanceof Set ? new Set([...v].map(cloneDeep))
            : Object.keys(v).reduce((o, k) => { o[k] = cloneDeep(v[k]); return o; }, Object.create(Object.getPrototypeOf(v)));
          const mergeInto = (t, s) => {
            for (const k of Object.keys(s)) {
              const sv = s[k], tv = t[k];
              if (Array.isArray(sv)) t[k] = mergeInto(Array.isArray(tv) ? tv : [], sv);
              else if (isPlain(sv)) t[k] = mergeInto(isPlain(tv) || Array.isArray(tv) ? tv : {}, sv);
              else if (sv !== undefined || !(k in t)) t[k] = sv;
            }
            return t;
          };
          const words = s => String(s == null ? '' : s).replace(/['’]/g, '').match(/[A-Z]{2,}(?=[A-Z][a-z]+[0-9]*|\b)|[A-Z]?[a-z]+[0-9]*|[A-Z]+|[0-9]+/g) || [];
          const cap = w => w.charAt(0).toUpperCase() + w.slice(1).toLowerCase();
          const lower = w => w.toLowerCase();
          const shuffle = c => {
            const a = Array.isArray(c) ? c.slice() : values(c);
            for (let i = a.length - 1; i > 0; i--) { const j = Math.floor(Math.random() * (i + 1)); [a[i], a[j]] = [a[j], a[i]]; }
            return a;
          };
          const each = (c, f) => { for (const [v, k] of entries(c)) if (f(v, k, c) === false) break; return c; };
          const num = a => (a || []).filter(v => v !== undefined && v !== null);
          return {
            get, set, has, unset,
            pick: (o, ...ps) => { const r = {}; if (o != null) ps.flat().forEach(p => { if (has(o, p) || String(p) in Object(o)) set(r, path(o, p), get(o, p)); }); return r; },
            omit: (o, ...ps) => { const r = o == null ? {} : cloneDeep(o); ps.flat().forEach(p => unset(r, p)); return r; },
            map: (c, f) => { f = iteratee(f); return entries(c).map(([v, k]) => f(v, k, c)); },
            filter: (c, f) => { f = iteratee(f); return entries(c).filter(([v, k]) => f(v, k, c)).map(e => e[0]); },
            reject: (c, f) => { f = iteratee(f); return entries(c).filter(([v, k]) => !f(v, k, c)).map(e => e[0]); },
            find: (c, f, from) => { f = iteratee(f); const e = entries(c).slice(from || 0).find(([v, k]) => f(v, k, c)); return e && e[0]; },
            findIndex: (a, f, from) => { f = iteratee(f); a = a || []; for (let i = from || 0; i < a.length; i++) if (f(a[i], i, a)) return i; return -1; },
            some: (c, f) => { f = iteratee(f); return entries(c).some(([v, k]) => f(v, k, c)); },
            every: (c, f) => { f = iteratee(f); return entries(c).every(([v, k]) => f(v, k, c)); },
            each, forEach: each,
            reduce: (c, f, acc) => { const es = entries(c); let i = 0; if (acc === undefined && es.length) acc = es[i++][0]; for (; i < es.length; i++) acc = f(acc, es[i][0], es[i][1], c); return acc; },
            includes: (c, v) => typeof c === 'string' ? c.includes(v) : values(c).includes(v),
            keys: o => o == null ? [] : Object.keys(Object(o)), values,
            mapValues: (o, f) => { f = iteratee(f); const r = {}; Object.keys(o || {}).forEach(k => { r[k] = f(o[k], k, o); }); return r; },
            assign: Object.assign,
            merge: (t, ...ss) => { t = t == null ? {} : Object(t); ss.forEach(s => { if (s != null) mergeInto(t, s); }); return t; },
            sortBy: (c, ...fs) => orderBy(c, fs.flat().length ? fs.flat() : [undefined], []),
            orderBy,
            groupBy: (c, f) => group(c, f, (r, k, v) => { (r[k] = own(r, k) ? r[k] : []).push(v); }),
            keyBy: (c, f) => group(c, f, (r, k, v) => { r[k] = v; }),
            countBy: (c, f) => group(c, f, (r, k) => { r[k] = (own(r, k) ? r[k] : 0) + 1; }),
            uniq: a => [...new Set(a || [])],
            uniqBy: (a, f) => { f = iteratee(f); const seen = new Set(); return (a || []).filter(v => { const k = f(v); return seen.has(k) ? false : (seen.add(k), true); }); },
            flatten: a => (a || []).flat(1), flattenDeep: a => (a || []).flat(Infinity),
            chunk: (a, n) => { n = Math.max(Math.trunc(n === undefined ? 1 : n) || 0, 0); const r = []; if (n) for (let i = 0; i < (a || []).length; i += n) r.push(a.slice(i, i + n)); return r; },
            compact: a => (a || []).filter(Boolean),
            head: a => (a || [])[0], first: a => (a || [])[0], last: a => (a || [])[(a || []).length - 1],
            sum: a => num(a).reduce((s, v) => s + v, 0),
            sumBy: (a, f) => { f = iteratee(f); return num((a || []).map(f)).reduce((s, v) => s + v, 0); },
            min: a => num(a).length ? num(a).reduce((m, v) => v < m ? v : m) : undefined,
            max: a => num(a).length ? num(a).reduce((m, v) => v > m ? v : m) : undefined,
            isEmpty: v => v == null ? true : Array.isArray(v) || typeof v === 'string' ? v.length === 0
              : v instanceof Map || v instanceof Set ? v.size === 0 : typeof v === 'object' ? Object.keys(v).length === 0 : true,
            isEqual, isMatch, cloneDeep, clone: v => Array.isArray(v) ? v.slice() : isObj(v) && typeof v !== 'function' ? Object.assign(Object.create(Object.getPrototypeOf(v)), v) : v,
            isArray: Array.isArray, isString: v => typeof v === 'string', isNumber: v => typeof v === 'number', isBoolean: v => typeof v === 'boolean',
            isFunction: v => typeof v === 'function', isObject: isObj, isPlainObject: isPlain, isNil: v => v == null, isNull: v => v === null,
            isUndefined: v => v === undefined,
            random: (lo, hi, fl) => {
              if (typeof hi === 'boolean') { fl = hi; hi = undefined; }
              if (typeof lo === 'boolean') { fl = lo; lo = undefined; }
              if (lo === undefined && hi === undefined) { lo = 0; hi = 1; } else if (hi === undefined) { hi = lo; lo = 0; }
              lo = Number(lo); hi = Number(hi);
              if (lo > hi) [lo, hi] = [hi, lo];
              return fl || lo % 1 || hi % 1 ? lo + Math.random() * (hi - lo) : lo + Math.floor(Math.random() * (hi - lo + 1));
            },
            sample: c => { const a = Array.isArray(c) ? c : values(c); return a[Math.floor(Math.random() * a.length)]; },
            shuffle,
            range: (s, e, st) => {
              if (e === undefined) { e = s; s = 0; }
              if (st === undefined) st = s < e ? 1 : -1;
              return Array.from({ length: Math.max(Math.ceil((e - s) / (st || 1)), 0) }, (_, i) => s + i * st);
            },
            times: (n, f) => Array.from({ length: Math.max(Math.trunc(n) || 0, 0) }, (_, i) => (f || (x => x))(i)),
            words,
            capitalize: s => cap(String(s == null ? '' : s)),
            upperFirst: s => { s = String(s == null ? '' : s); return s.charAt(0).toUpperCase() + s.slice(1); },
            camelCase: s => words(s).map((w, i) => i ? cap(w) : lower(w)).join(''),
            kebabCase: s => words(s).map(lower).join('-'),
            snakeCase: s => words(s).map(lower).join('_'),
            startCase: s => words(s).map(w => w.charAt(0).toUpperCase() + w.slice(1)).join(' '),
            trim: (s, chars) => {
              s = String(s == null ? '' : s);
              if (chars === undefined) return s.trim();
              const c = String(chars).replace(/[\\\]^-]/g, '\\$&');
              return s.replace(new RegExp('^[' + c + ']+|[' + c + ']+$', 'g'), '');
            },
            padStart: (s, n, chars) => String(s == null ? '' : s).padStart(n, chars === undefined ? ' ' : chars),
            padEnd: (s, n, chars) => String(s == null ? '' : s).padEnd(n, chars === undefined ? ' ' : chars),
          };
        })()
        """;

    // NOTE: a moment subset: moment(), moment(ms | Date | ISO 8601 string | moment), moment.utc, moment.unix, format tokens
    // (YYYY YY MMMM MMM MM M Do DD D dddd ddd dd d HH H hh h mm m ss s SSS SS S A a Z ZZ X x Q, [literal]), add/subtract, startOf/endOf,
    // diff, isBefore/isAfter/isSame, utc/local and the getter/setters. No parsing with a format string (moment(text, 'DD/MM/YYYY') parses
    // text as ISO), no locales, durations, time zones beyond UTC and the machine's, or relative time (fromNow). Swap in moment.js if needed.
    const string Moment = """
        (() => {
          const UNITS = { y: 'year', year: 'year', years: 'year', Q: 'quarter', quarter: 'quarter', quarters: 'quarter', M: 'month', month: 'month',
            months: 'month', w: 'week', week: 'week', weeks: 'week', d: 'day', D: 'day', day: 'day', days: 'day', date: 'day', dates: 'day',
            h: 'hour', hour: 'hour', hours: 'hour', m: 'minute', minute: 'minute', minutes: 'minute', s: 'second', second: 'second',
            seconds: 'second', ms: 'millisecond', millisecond: 'millisecond', milliseconds: 'millisecond' };
          const unit = u => {
            const n = UNITS[u] || UNITS[String(u).toLowerCase()];
            if (!n) throw new Error("moment: unknown unit '" + u + "'");
            return n;
          };
          const MS = { millisecond: 1, second: 1e3, minute: 6e4, hour: 36e5, day: 864e5, week: 6048e5 };
          const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
          const DAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
          const pad = (n, l) => String(n).padStart(l || 2, '0');
          const ordinal = n => { const s = ['th', 'st', 'nd', 'rd'], v = n % 100; return n + (s[(v - 20) % 10] || s[v] || s[0]); };
          // As in moment: a date-only string is midnight local time (UTC for moment.utc), as is a time without an offset.
          const parseText = (s, utc) => {
            s = s.trim();
            if (/^\d{4}-\d\d-\d\d$/.test(s)) s += 'T00:00:00';
            if (utc && /^\d{4}-\d\d-\d\dT[\d:.]+$/.test(s)) s += 'Z';
            return Date.parse(s);
          };
          const time = (x, utc) => x === undefined ? Date.now() : x === null ? NaN : x instanceof Moment ? x.valueOf() : x instanceof Date ? x.getTime()
            : typeof x === 'number' ? x : typeof x === 'string' ? parseText(x, utc) : NaN;
          const monthDiff = (a, b) => {
            if (a.date() < b.date()) return -monthDiff(b, a);
            const whole = (b.year() - a.year()) * 12 + (b.month() - a.month()), anchor = a.clone().add(whole, 'month');
            const adjust = b - anchor < 0
              ? (b - anchor) / (anchor - a.clone().add(whole - 1, 'month'))
              : (b - anchor) / (a.clone().add(whole + 1, 'month') - anchor);
            return -(whole + adjust) || 0;
          };
          class Moment {
            constructor(t, utc) { this._d = new Date(t); this._utc = !!utc; }
            _g(n) { return this._d[(this._utc ? 'getUTC' : 'get') + n](); }
            _s(n, ...v) { this._d[(this._utc ? 'setUTC' : 'set') + n](...v); return this; }
            isValid() { return !isNaN(this._d.getTime()); }
            valueOf() { return this._d.getTime(); }
            unix() { return Math.floor(this.valueOf() / 1000); }
            toDate() { return new Date(this.valueOf()); }
            toISOString() { return this.isValid() ? this._d.toISOString() : null; }
            toJSON() { return this.toISOString(); }
            toString() { return this.format('ddd MMM DD YYYY HH:mm:ss [GMT]ZZ'); }
            clone() { return new Moment(this.valueOf(), this._utc); }
            utc() { this._utc = true; return this; }
            local() { this._utc = false; return this; }
            isUTC() { return this._utc; }
            utcOffset() { return this._utc ? 0 : -this._d.getTimezoneOffset(); }
            day() { return this._g('Day'); }
            daysInMonth() { return new Date(Date.UTC(this.year(), this.month() + 1, 0)).getUTCDate(); }
            add(n, u) {
              if (n !== null && typeof n === 'object') { Object.keys(n).forEach(k => this.add(n[k], k)); return this; }
              n = Number(n);
              u = u === undefined ? 'millisecond' : unit(u);
              if (u === 'year' || u === 'quarter' || u === 'month') {
                const day = this.date();
                this._s('Date', 1)._s('Month', this.month() + n * (u === 'year' ? 12 : u === 'quarter' ? 3 : 1));
                return this._s('Date', Math.min(day, this.daysInMonth()));
              }
              if (u === 'day' || u === 'week') return this._s('Date', this.date() + n * (u === 'week' ? 7 : 1));
              this._d = new Date(this.valueOf() + n * MS[u]);
              return this;
            }
            subtract(n, u) {
              if (n !== null && typeof n === 'object') { const o = {}; Object.keys(n).forEach(k => { o[k] = -n[k]; }); return this.add(o); }
              return this.add(-n, u);
            }
            startOf(u) {
              u = unit(u);
              if (u === 'year') this._s('Month', 0, 1);
              else if (u === 'quarter') this._s('Month', this.month() - this.month() % 3, 1);
              else if (u === 'month') this._s('Date', 1);
              else if (u === 'week') this._s('Date', this.date() - this.day());
              if (u === 'hour') this._s('Minutes', 0, 0, 0);
              else if (u === 'minute') this._s('Seconds', 0, 0);
              else if (u === 'second') this._s('Milliseconds', 0);
              else if (u !== 'millisecond') this._s('Hours', 0, 0, 0, 0);
              return this;
            }
            endOf(u) { return this.startOf(u).add(1, u).subtract(1, 'millisecond'); }
            diff(x, u, float) {
              const b = moment(x);
              u = u === undefined ? 'millisecond' : unit(u);
              let out;
              if (u === 'year' || u === 'quarter' || u === 'month') out = monthDiff(this, b) / (u === 'year' ? 12 : u === 'quarter' ? 3 : 1);
              else out = (this - b - (u === 'day' || u === 'week' ? (b.utcOffset() - this.utcOffset()) * 6e4 : 0)) / MS[u];
              return float ? out : out < 0 ? Math.ceil(out) || 0 : Math.floor(out);
            }
            isBefore(x, u) { return u === undefined ? this.valueOf() < moment(x).valueOf() : this.clone().endOf(u).valueOf() < moment(x).valueOf(); }
            isAfter(x, u) { return u === undefined ? this.valueOf() > moment(x).valueOf() : moment(x).valueOf() < this.clone().startOf(u).valueOf(); }
            isSame(x, u) {
              const t = moment(x).valueOf();
              return u === undefined ? this.valueOf() === t : this.clone().startOf(u).valueOf() <= t && t <= this.clone().endOf(u).valueOf();
            }
            format(f) {
              if (!this.isValid()) return 'Invalid date';
              f = f === undefined ? (this._utc ? 'YYYY-MM-DDTHH:mm:ss[Z]' : 'YYYY-MM-DDTHH:mm:ssZ') : String(f);
              const y = this.year(), M = this.month(), D = this.date(), d = this.day(), H = this.hour(), m = this.minute(), s = this.second(),
                S = this.millisecond(), off = this.utcOffset();
              const zone = sep => (off < 0 ? '-' : '+') + pad(Math.floor(Math.abs(off) / 60)) + sep + pad(Math.abs(off) % 60);
              const t = {
                YYYY: () => pad(y, 4), YY: () => pad(y % 100), MMMM: () => MONTHS[M], MMM: () => MONTHS[M].slice(0, 3), MM: () => pad(M + 1), M: () => M + 1,
                Do: () => ordinal(D), DD: () => pad(D), D: () => D, dddd: () => DAYS[d], ddd: () => DAYS[d].slice(0, 3), dd: () => DAYS[d].slice(0, 2),
                d: () => d, HH: () => pad(H), H: () => H, hh: () => pad(H % 12 || 12), h: () => H % 12 || 12, mm: () => pad(m), m: () => m,
                ss: () => pad(s), s: () => s, SSS: () => pad(S, 3), SS: () => pad(Math.floor(S / 10)), S: () => Math.floor(S / 100),
                A: () => H < 12 ? 'AM' : 'PM', a: () => H < 12 ? 'am' : 'pm', ZZ: () => zone(''), Z: () => zone(':'),
                X: () => this.unix(), x: () => this.valueOf(), Q: () => Math.floor(M / 3) + 1,
              };
              return f.replace(/\[([^\]]*)]|YYYY|YY|MMMM|MMM|MM|M|Do|DD|D|dddd|ddd|dd|d|HH|H|hh|h|mm|m|ss|s|SSS|SS|S|A|a|ZZ|Z|X|x|Q/g,
                (tok, lit) => lit !== undefined ? lit : String(t[tok]()));
            }
          }
          for (const [names, n] of [[['year', 'years'], 'FullYear'], [['month', 'months'], 'Month'], [['date', 'dates'], 'Date'],
            [['hour', 'hours'], 'Hours'], [['minute', 'minutes'], 'Minutes'], [['second', 'seconds'], 'Seconds'], [['millisecond', 'milliseconds'], 'Milliseconds']])
            for (const name of names) Moment.prototype[name] = function (v) { return v === undefined ? this._g(n) : this._s(n, v); };
          const moment = x => x instanceof Moment ? x.clone() : new Moment(time(x, false), false);
          return Object.assign(moment, {
            utc: x => new Moment(time(x, true), true),
            unix: s => new Moment(Number(s) * 1000, false),
            isMoment: x => x instanceof Moment,
            now: () => Date.now(),
            fn: Moment.prototype,
          });
        })()
        """;
}
