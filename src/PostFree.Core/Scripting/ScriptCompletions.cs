using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Core.Scripting;

public enum CompletionKind { Property, Method, Variable, Header, JsonPath, Snippet, Keyword, Schema, Table, Column, Function, Local }

/// <summary>
/// One suggestion. Accepting it replaces the script from <see cref="CompletionResult.Start"/> up to the caret with
/// <see cref="Insert"/> and puts the caret at <see cref="Caret"/> (an index into <see cref="Insert"/>).
/// </summary>
public sealed record CompletionItem(string Label, CompletionKind Kind, string Insert, int Caret, string? Signature, string? Doc)
{
    /// <summary>A group (a submenu such as <c>infra.</c>): accepting it opens the suggestions of the next level.</summary>
    public bool Reopens { get; init; }
}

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
    /// <summary>Iteration data of a collection run (<c>pf.iterationData</c>).</summary>
    public IReadOnlyCollection<string> Data { get; init; } = [];
    public IReadOnlyCollection<string> ResponseHeaders { get; init; } = [];
    /// <summary>Property paths of the last response's JSON body (<see cref="ScriptCompletions.JsonPaths"/>), computed on first use.</summary>
    public Lazy<IReadOnlyList<string>>? ResponseJsonPaths { get; init; }
    /// <summary>Labels accepted recently, most recent first: ranks ties.</summary>
    public IReadOnlyList<string> Recent { get; init; } = [];
    /// <summary>The workspace's library modules as <c>require</c> takes them (<c>scripts/auth/login</c>).</summary>
    public IReadOnlyCollection<string> Modules { get; init; } = [];

    static readonly ConditionalWeakTable<ResponseData, Lazy<IReadOnlyList<string>>> PathCache = new();

    /// <summary>Copies the names out of <paramref name="vars"/>; the response's JSON paths are parsed lazily, once per response.</summary>
    public static CompletionContext For(ScriptStage stage, VariableContext? vars, ResponseData? response = null, IReadOnlyList<string>? recent = null,
        IReadOnlyCollection<string>? modules = null) => new()
    {
        Modules = modules ?? [],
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
/// The <c>pf.*</c> surface <see cref="ScriptEngine"/> supports (its prelude and <c>__pf_*</c> bindings), plus context-aware completion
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
        new("deep", "deep: Assertion", "Makes a following equal or oneOf compare deeply.", "assertion"),
        new("keys", "keys(...names: string[])", "Has exactly these keys (after include / contain: at least these; after any: at least one).", "assertion"),
        new("any", "any: Assertion", "A following keys check passes with at least one of the keys.", "assertion"),
        new("all", "all: Assertion", "A following keys check needs every key (the default).", "assertion"),
        new("oneOf", "oneOf(values: any[])", "The value is one of these (=== , or deep after .deep).", "assertion"),
        new("within", "within(low: number, high: number)", "low <= value <= high.", "assertion"),
        new("members", "members(values: any[])", "The same members in any order (after include / contain: at least these).", "assertion"),
        new("instanceOf", "instanceOf(constructor)", "value instanceof constructor (e.g. Date, Array).", "assertion"),
        new("closeTo", "closeTo(n: number, delta: number)", "Within delta of n.", "assertion"),
        new("satisfy", "satisfy(fn: (value) => boolean)", "fn returns true for the value.", "assertion"),
        new("startWith", "startWith(text: string)", "The string starts with text.", "assertion"),
        new("endWith", "endWith(text: string)", "The string ends with text.", "assertion"),
        new("throw", "throw(error?: class | string | RegExp)", "The function throws (optionally this error class or message).", "assertion"),
        new("nested", "nested: Assertion", "A following property takes a path, such as 'data.items[0].id'.", "assertion"),
        new("NaN", "NaN: Assertion", "Asserts the value is NaN.", "assertion"),
        new("finite", "finite: Assertion", "Asserts the value is a finite number.", "assertion"),
        new("jsonSchema", "jsonSchema(schema: object)", "Matches the JSON Schema (type, properties, required, items, enum, $ref, ...); the failure names the path.", "assertion"),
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

    /// <summary>The lodash subset the engine bundles (declared before <see cref="Types"/>, which reads it).</summary>
    static readonly Member[] Lodash =
    [
        new("get", "get(obj, path: string | string[], default?)", "The value at path ('a.b[0].c'), or default."),
        new("set", "set(obj, path, value)", "Sets the value at path, creating objects and arrays on the way."),
        new("has", "has(obj, path): boolean", "Whether path is an own property chain of obj."),
        new("pick", "pick(obj, ...paths): object", "A new object with only these paths."),
        new("omit", "omit(obj, ...paths): object", "A deep copy without these paths."),
        new("map", "map(collection, iteratee): any[]", "Maps an array or an object's values; iteratee can be a property name."),
        new("filter", "filter(collection, predicate): any[]", "Elements matching the predicate (function, property, { matches } or [key, value])."),
        new("find", "find(collection, predicate)", "The first matching element."),
        new("findIndex", "findIndex(array, predicate): number", "Index of the first match, or -1."),
        new("some", "some(collection, predicate): boolean", "Whether any element matches."),
        new("every", "every(collection, predicate): boolean", "Whether every element matches."),
        new("each", "each(collection, fn)", "Calls fn(value, key); returning false stops."),
        new("forEach", "forEach(collection, fn)", "Alias of each."),
        new("reduce", "reduce(collection, fn, accumulator?)", "Folds the collection."),
        new("includes", "includes(collection, value): boolean", "Whether the array, object values or string contain value."),
        new("keys", "keys(obj): string[]", "Own enumerable keys."),
        new("values", "values(obj): any[]", "Own enumerable values."),
        new("mapValues", "mapValues(obj, iteratee): object", "An object with the same keys and mapped values."),
        new("merge", "merge(target, ...sources)", "Deep-merges sources into target."),
        new("assign", "assign(target, ...sources)", "Object.assign."),
        new("sortBy", "sortBy(collection, ...iteratees): any[]", "Stable ascending sort by the iteratees."),
        new("orderBy", "orderBy(collection, iteratees[], orders: ('asc' | 'desc')[]): any[]", "Sort with a direction per key."),
        new("groupBy", "groupBy(collection, iteratee): object", "Key → elements with that key."),
        new("keyBy", "keyBy(collection, iteratee): object", "Key → last element with that key."),
        new("countBy", "countBy(collection, iteratee): object", "Key → count."),
        new("uniq", "uniq(array): any[]", "Without duplicates."),
        new("uniqBy", "uniqBy(array, iteratee): any[]", "Without duplicates by the iteratee's value."),
        new("flatten", "flatten(array): any[]", "One level flatter."),
        new("flattenDeep", "flattenDeep(array): any[]", "Fully flattened."),
        new("chunk", "chunk(array, size = 1): any[][]", "Splits into groups of size."),
        new("compact", "compact(array): any[]", "Without falsy values."),
        new("head", "head(array)", "The first element (also first)."),
        new("last", "last(array)", "The last element."),
        new("sum", "sum(array): number", "Sum of the numbers."),
        new("sumBy", "sumBy(array, iteratee): number", "Sum of the iteratee's values."),
        new("min", "min(array)", "The smallest value."),
        new("max", "max(array)", "The largest value."),
        new("isEmpty", "isEmpty(value): boolean", "True for null, '', [], {} and empty maps or sets."),
        new("isEqual", "isEqual(a, b): boolean", "Deep equality."),
        new("cloneDeep", "cloneDeep(value)", "A deep copy."),
        new("isArray", "isArray(value): boolean", "Array.isArray."),
        new("isString", "isString(value): boolean", "Whether value is a string."),
        new("isNumber", "isNumber(value): boolean", "Whether value is a number."),
        new("isObject", "isObject(value): boolean", "Whether value is an object or function."),
        new("isNil", "isNil(value): boolean", "Whether value is null or undefined."),
        new("random", "random(lower = 0, upper = 1, floating?): number", "A random number in [lower, upper] (integers unless floating)."),
        new("sample", "sample(collection)", "A random element."),
        new("shuffle", "shuffle(collection): any[]", "A shuffled copy."),
        new("range", "range(start = 0, end, step = 1): number[]", "Numbers from start up to (not including) end."),
        new("times", "times(n, fn): any[]", "Results of fn(0) to fn(n - 1)."),
        new("capitalize", "capitalize(text): string", "First letter upper case, the rest lower case."),
        new("camelCase", "camelCase(text): string", "fooBar."),
        new("kebabCase", "kebabCase(text): string", "foo-bar."),
        new("snakeCase", "snakeCase(text): string", "foo_bar."),
        new("startCase", "startCase(text): string", "Foo Bar."),
        new("trim", "trim(text, chars?): string", "Removes whitespace (or chars) from both ends."),
        new("padStart", "padStart(text, length, chars = ' '): string", "Pads on the left to length."),
        new("padEnd", "padEnd(text, length, chars = ' '): string", "Pads on the right to length."),
    ];

    /// <summary>Member lists by type key. "global" holds what a script sees at the top level.</summary>
    static readonly Dictionary<string, Member[]> Types = new()
    {
        ["global"] =
        [
            new("pf", "pf", "The PostFree scripting API.", "pf"),
            new("console", "console", "Writes to the response's Console tab.", "console"),
            new("btoa", "btoa(text: string): string", "Base64-encodes a Latin-1 string."),
            new("atob", "atob(base64: string): string", "Decodes Base64 to a Latin-1 string."),
            new("CryptoJS", "CryptoJS", "crypto-js subset: hashes, HMAC, PBKDF2, AES and encoders (also require('crypto-js')).", "cryptojs"),
            new("_", "_", "lodash subset (also require('lodash')).", "lodash"),
            new("setTimeout", "setTimeout(fn: () => void, ms: number): number", "Calls fn after ms milliseconds, once the script's own code is done; counts toward the script timeout."),
            new("clearTimeout", "clearTimeout(id: number)", "Cancels a setTimeout or setInterval."),
            new("setInterval", "setInterval(fn: () => void, ms: number): number", "Calls fn every ms milliseconds until clearInterval."),
            new("clearInterval", "clearInterval(id: number)", "Cancels a setInterval or setTimeout."),
            new("require", "require(name: 'crypto-js' | 'lodash' | 'moment' | 'uuid' | 'atob' | 'btoa')", "Loads a bundled library."),
        ],
        ["pf"] =
        [
            new("environment", "environment: VariableScope", "Variables of the active environment.", "environment"),
            new("variables", "variables: VariableScope", "Every scope, narrowest wins (local, data, environment, collection, globals); set writes local.", "variables"),
            new("collectionVariables", "collectionVariables: VariableScope", "Variables of the request's collection.", "collectionVariables"),
            new("globals", "globals: VariableScope", "Workspace-wide global variables.", "globals"),
            new("iterationData", "iterationData: VariableScope", "The current row of a collection run's data file.", "iterationData"),
            new("request", "request: Request", "The request being sent; a pre-request script's changes to it are sent.", "request", PreBoost: true),
            new("response", "response: Response", "The response received.", "response", PostOnly: true),
            new("test", "test(name: string, fn: () => void | Promise)", "Records a named test: it passes unless fn throws (an async fn: rejects).", "test", PostOnly: true),
            new("expect", "expect(value): Assertion", "Starts a Chai-style assertion chain.", "assertion", PostOnly: true),
            new("sendRequest", "sendRequest(request: string | { url, method, header, body, auth, timeout }, callback?: (err, res: Response) => void): Promise<Response> | undefined",
                "Sends another request; the callback gets the response. Without a callback, returns a promise: const res = await pf.sendRequest(...)."),
            new("cookies", "cookies", "The cookies sent to the request's URL.", "cookies"),
            new("sleep", "sleep(ms: number)", "Waits, for polling and rate limits; counts toward the script timeout."),
            new("visualizer", "visualizer", "Renders an HTML view of the response from a template and data.", "visualizer", PostOnly: true),
            new("execution", "execution", "Runs another saved request, skips this one, or picks the next one in a collection run.", "execution"),
            new("info", "info", "The request's name and id, the event (prerequest / test) and the collection run's iteration.", "info"),
            new("crypto", "crypto", "PostFree extension: hashes, HMAC, AES-GCM, RSA, ECDSA, JWT and random values.", "pfCrypto"),
            new("tools", "tools", "PostFree extension: the offline developer tools (encoders, converters, TOTP, compression, ...).", "pfTools"),
        ],
        ["pfTools"] =
        [
            new("run", "run(toolId: string, input: string, options?): string", "Runs a developer tool (ids from list()); throws on bad input."),
            new("result", "result(toolId: string, input: string, options?): { output, fields, error }", "Runs a tool and returns its whole result, errors included."),
            new("list", "list(): { id, name, category, description }[]", "The tools scripts can run (offline ones; no network tools)."),
            new("find", "find(query: string): { id, name, category, description }[]", "The tools whose id, name, category or description contains query."),
            new("options", "options(toolId: string): { key, label, kind, default, choices }[] | null", "A tool's options, for run(id, input, { key: value })."),
            new("totp", "totp(secretOrOtpauthUri: string): string", "The current TOTP code (2FA) for a base32 secret or an otpauth:// URI."),
            new("base64", "base64(text: string, decode = false): string", "Base64 encode, or decode with decode = true."),
            new("hex", "hex(text: string, decode = false): string", "UTF-8 text as hex, or hex back to text."),
            new("url", "url(text: string, decode = false): string", "Percent-encodes a query value, or decodes one."),
            new("html", "html(text: string, decode = false): string", "Escapes HTML entities, or turns them back into text."),
            new("gzip", "gzip(text: string, options?): string", "gzip-compresses text; returns Base64."),
            new("gunzip", "gunzip(base64: string, options?): string", "Decompresses gzip, zlib, deflate or brotli (auto-detected) to text."),
            new("timestamp", "timestamp(text?: string): object", "A Unix time or date in every format (empty: now)."),
            new("formatJson", "formatJson(value: string | object, { indent?, sort? }?): string", "Pretty-printed JSON ('2 spaces', '4 spaces', 'Tab'; sort keys)."),
            new("minifyJson", "minifyJson(value: string | object): string", "JSON without whitespace."),
            new("jsonPath", "jsonPath(value: string | object, path: string): any", "Evaluates a JSONPath (RFC 9535) query; returns the matches."),
            new("jsonToYaml", "jsonToYaml(value: string | object): string", "JSON as YAML, keeping key order."),
            new("yamlToJson", "yamlToJson(text: string): any", "YAML parsed to a value (a multi-document stream: an array)."),
            new("csvToJson", "csvToJson(text: string, { delimiter?, header?, nested?, infer? }?): object[]", "CSV rows as objects."),
            new("jsonToCsv", "jsonToCsv(value: string | object[], { delimiter? }?): string", "An array of objects as CSV; nested objects become dotted columns."),
            new("xmlToJson", "xmlToJson(text: string): any", "XML as a value: attributes as @name, text as #text."),
            new("jsonToXml", "jsonToXml(value: string | object): string", "A value as XML."),
            new("case", "case(text: string, to: string): string", "Converts identifiers: 'camelCase', 'PascalCase', 'snake_case', 'kebab-case', 'Title Case'…"),
        ],
        ["pfCrypto"] =
        [
            new("hash", "hash(alg: string, data, enc = 'hex'): string", "Digest: 'md5', 'sha1', 'sha256', 'sha384', 'sha512', 'sha3-256', ..."),
            new("hmac", "hmac(alg: string, key, data, enc = 'hex'): string", "HMAC of data with key."),
            new("randomBytes", "randomBytes(n: number, enc = 'hex'): string", "n cryptographically random bytes."),
            new("uuid", "uuid(version = 4): string", "A random UUID (4) or a time-ordered one (7)."),
            new("aesGcmEncrypt", "aesGcmEncrypt(key, plaintext, { iv?, aad?, enc = 'base64' }?): string", "AES-GCM; returns nonce | ciphertext | tag."),
            new("aesGcmDecrypt", "aesGcmDecrypt(key, data: string, { aad?, enc = 'base64', output = 'utf8' }?): string", "Opens aesGcmEncrypt's output."),
            new("rsaEncrypt", "rsaEncrypt(publicPem, data, { padding = 'oaep-sha256', enc = 'base64' }?): string", "RSA encryption ('oaep-sha256', 'oaep-sha1', 'pkcs1')."),
            new("rsaDecrypt", "rsaDecrypt(privatePem, data: string, { padding, enc = 'base64', output = 'utf8' }?): string", "RSA decryption."),
            new("rsaSign", "rsaSign(privatePem, data, { hash = 'sha256', pss = false, enc = 'base64' }?): string", "RSA signature (PKCS#1 v1.5 or PSS)."),
            new("rsaVerify", "rsaVerify(pem, data, signature: string, { hash, pss, enc }?): boolean", "Checks an RSA signature."),
            new("ecSign", "ecSign(privatePem, data, { hash?, enc = 'base64' }?): string", "ECDSA signature (r|s, as in JOSE)."),
            new("ecVerify", "ecVerify(pem, data, signature: string, { hash?, enc }?): boolean", "Checks an ECDSA signature."),
            new("jwt", "jwt", "Sign, decode and verify JWTs.", "pfJwt"),
        ],
        ["pfJwt"] =
        [
            new("sign", "sign(payload: object | string, keyOrSecret, { alg = 'HS256', header }?): string", "A signed token (HS*, RS*, PS*, ES* or none)."),
            new("decode", "decode(token: string): { header, payload, signature }", "Reads a token without verifying it."),
            new("verify", "verify(token: string, keyOrSecret): boolean", "Checks the signature with a secret or a PEM public key."),
        ],
        ["cryptojs"] =
        [
            new("enc", "enc", "Encoders: Hex, Base64, Base64url, Utf8, Latin1, Utf16.", "cryptoEnc"),
            new("lib", "lib", "WordArray and CipherParams.", "cryptoLib"),
            new("AES", "AES", "AES encrypt/decrypt with a passphrase or a key.", "cryptoAes"),
            new("HmacSHA256", "HmacSHA256(message, key): WordArray", "HMAC-SHA256.", "wordArray"),
            new("HmacSHA1", "HmacSHA1(message, key): WordArray", "HMAC-SHA1.", "wordArray"),
            new("HmacSHA384", "HmacSHA384(message, key): WordArray", "HMAC-SHA384.", "wordArray"),
            new("HmacSHA512", "HmacSHA512(message, key): WordArray", "HMAC-SHA512.", "wordArray"),
            new("HmacMD5", "HmacMD5(message, key): WordArray", "HMAC-MD5.", "wordArray"),
            new("SHA256", "SHA256(message): WordArray", "SHA-256 digest.", "wordArray"),
            new("SHA1", "SHA1(message): WordArray", "SHA-1 digest.", "wordArray"),
            new("SHA384", "SHA384(message): WordArray", "SHA-384 digest.", "wordArray"),
            new("SHA512", "SHA512(message): WordArray", "SHA-512 digest.", "wordArray"),
            new("MD5", "MD5(message): WordArray", "MD5 digest.", "wordArray"),
            new("PBKDF2", "PBKDF2(password, salt, { keySize = 4, iterations = 250000, hasher = algo.SHA256 }?): WordArray", "PBKDF2 key (keySize in 32-bit words).", "wordArray"),
            new("mode", "mode", "Cipher modes: CBC, ECB, CTR.", "cryptoMode"),
            new("pad", "pad", "Paddings: Pkcs7, NoPadding.", "cryptoPad"),
            new("algo", "algo", "Hashers for PBKDF2: MD5, SHA1, SHA256, SHA384, SHA512.", "cryptoAlgo"),
            new("format", "format", "Ciphertext formats: OpenSSL (default), Hex."),
        ],
        ["cryptoEnc"] =
        [
            new("Hex", "Hex", "Hexadecimal.", "encoder"),
            new("Base64", "Base64", "Base64.", "encoder"),
            new("Base64url", "Base64url", "URL-safe Base64 without padding.", "encoder"),
            new("Utf8", "Utf8", "UTF-8 text.", "encoder"),
            new("Latin1", "Latin1", "One byte per character.", "encoder"),
            new("Utf16", "Utf16", "UTF-16 big-endian (also Utf16BE, Utf16LE).", "encoder"),
        ],
        ["encoder"] =
        [
            new("parse", "parse(text: string): WordArray", "Text to bytes.", "wordArray"),
            new("stringify", "stringify(bytes: WordArray): string", "Bytes to text."),
        ],
        ["wordArray"] =
        [
            new("toString", "toString(encoder = CryptoJS.enc.Hex): string", "The bytes as text, e.g. toString(CryptoJS.enc.Base64)."),
            new("words", "words: number[]", "Big-endian 32-bit words."),
            new("sigBytes", "sigBytes: number", "Number of bytes."),
            new("concat", "concat(other: WordArray): WordArray", "Appends other's bytes (changes this one).", "wordArray"),
            new("clone", "clone(): WordArray", "A copy.", "wordArray"),
            new("clamp", "clamp(): WordArray", "Drops bits past sigBytes.", "wordArray"),
        ],
        ["cryptoLib"] =
        [
            new("WordArray", "WordArray", "create(words, sigBytes) | create(Uint8Array), random(n).", "wordArrayClass"),
            new("CipherParams", "CipherParams", "create({ ciphertext, salt?, iv? })."),
        ],
        ["wordArrayClass"] =
        [
            new("create", "create(words?: number[] | Uint8Array, sigBytes?: number): WordArray", "Bytes from words or a Uint8Array.", "wordArray"),
            new("random", "random(n: number): WordArray", "n cryptographically random bytes.", "wordArray"),
        ],
        ["cryptoAes"] =
        [
            new("encrypt", "encrypt(message, keyOrPassphrase, { iv, mode, padding }?): CipherParams",
                "A string key is a passphrase (OpenSSL format, Base64 'U2FsdGVkX1...'); a WordArray key needs cfg.iv except in ECB.", "cipherParams"),
            new("decrypt", "decrypt(ciphertext: string | CipherParams, keyOrPassphrase, { iv, mode, padding }?): WordArray",
                "The plaintext bytes; use .toString(CryptoJS.enc.Utf8) for text.", "wordArray"),
        ],
        ["cipherParams"] =
        [
            new("toString", "toString(format?): string", "Base64 (OpenSSL format: with the salt for a passphrase)."),
            new("ciphertext", "ciphertext: WordArray", "The encrypted bytes.", "wordArray"),
            new("key", "key: WordArray", "The key used (derived from the passphrase).", "wordArray"),
            new("iv", "iv: WordArray", "The IV used.", "wordArray"),
            new("salt", "salt: WordArray", "The passphrase salt (8 bytes).", "wordArray"),
        ],
        ["cryptoMode"] = [new("CBC", "CBC", "Cipher block chaining (default)."), new("ECB", "ECB", "Electronic codebook (no IV)."), new("CTR", "CTR", "Counter mode.")],
        ["cryptoPad"] = [new("Pkcs7", "Pkcs7", "PKCS#7 (default)."), new("NoPadding", "NoPadding", "None: data must fill whole blocks (CBC, ECB).")],
        ["cryptoAlgo"] =
        [
            new("SHA256", "SHA256", "SHA-256."), new("SHA1", "SHA1", "SHA-1."), new("SHA384", "SHA384", "SHA-384."),
            new("SHA512", "SHA512", "SHA-512."), new("MD5", "MD5", "MD5 (not for PBKDF2)."),
        ],
        ["lodash"] = Lodash,
        ["visualizer"] =
        [
            new("set", "set(template: string, data?: object)", "Renders the Handlebars-style template with data ({{x}} escaped, {{{x}}} raw, #each, #if, #unless, #with); the last call wins."),
            new("clear", "clear()", "Removes the visualization."),
        ],
        ["environment"] = [.. ScopeMembers, new("name", "name: string | undefined", "The active environment's name.")],
        ["cookies"] =
        [
            new("get", "get(name: string): string | undefined", "The cookie's value."),
            new("has", "has(name: string): boolean", "Whether the cookie is set."),
            new("toObject", "toObject(): object", "All of the URL's cookies as a name → value object."),
            new("set", "set(name: string, value: any)", "Sets a cookie for the URL's host; a pre-request script's is sent."),
            new("unset", "unset(name: string)", "Removes the cookie."),
        ],
        ["test"] = [new("skip", "skip(name: string, fn?)", "Doesn't run the test; notes it in the Console tab.")],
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
            new("to", "to", "Response assertions: to.have.status / header / body / jsonBody / jsonSchema, to.be.ok / success / clientError / notFound / json, to.not.", "responseTo"),
            new("status", "status: string", "The reason phrase, e.g. 'OK'."),
            new("responseTime", "responseTime: number", "Time taken, in milliseconds."),
            new("responseSize", "responseSize: number", "Body size, in bytes."),
        ],
        ["responseTo"] =
        [
            new("have", "have", "status, header, body, jsonBody and jsonSchema assertions.", "responseHave"),
            new("be", "be", "Status class and content assertions: ok, success, clientError, notFound, json, ...", "responseBe"),
            new("not", "not", "Negates the response assertion that follows.", "responseTo"),
        ],
        ["responseHave"] =
        [
            new("status", "status(code: number | string)", "Throws unless the status code (or reason phrase) matches."),
            new("header", "header(name: string, value?: string)", "Throws unless the response has this header (with this value when given)."),
            new("body", "body(text?: string | RegExp)", "Throws unless the body is non-empty, equals the text, or matches the regular expression."),
            new("jsonBody", "jsonBody(path?: string | object, value?)", "Throws unless the body is JSON, has the property path (e.g. 'data.items[0].id'), equals the object, or the path has the value."),
            new("jsonSchema", "jsonSchema(schema: object)", "Throws unless the JSON body matches the schema; the error names the failing paths."),
        ],
        ["responseBe"] =
        [
            new("ok", "ok", "Throws unless the status is 2xx."),
            new("success", "success", "Throws unless the status is 2xx."),
            new("clientError", "clientError", "Throws unless the status is 4xx."),
            new("serverError", "serverError", "Throws unless the status is 5xx."),
            new("error", "error", "Throws unless the status is 4xx or 5xx."),
            new("redirection", "redirection", "Throws unless the status is 3xx."),
            new("info", "info", "Throws unless the status is 1xx."),
            new("created", "created", "Throws unless the status is 201."),
            new("accepted", "accepted", "Throws unless the status is 202."),
            new("noContent", "noContent", "Throws unless the status is 204."),
            new("badRequest", "badRequest", "Throws unless the status is 400."),
            new("unauthorized", "unauthorized", "Throws unless the status is 401."),
            new("forbidden", "forbidden", "Throws unless the status is 403."),
            new("notFound", "notFound", "Throws unless the status is 404."),
            new("rateLimited", "rateLimited", "Throws unless the status is 429."),
            new("json", "json", "Throws unless the body parses as JSON."),
            new("withBody", "withBody", "Throws unless the body is non-empty."),
        ],
        ["info"] =
        [
            new("requestName", "requestName: string", "The request's name."),
            new("requestId", "requestId: string", "The request's id."),
            new("eventName", "eventName: 'prerequest' | 'test'", "The stage running: 'prerequest' or 'test' (post-response)."),
            new("iteration", "iteration: number", "The collection run's iteration, from 0 (0 outside a run)."),
            new("iterationCount", "iterationCount: number", "How many iterations the collection run has (1 outside a run)."),
        ],
        ["assertion"] = Assertion,
        ["execution"] =
        [
            .. SetNextRequest,
            new("runRequest", "runRequest(nameOrId: string, callback?): Promise<Response | null>",
                "Runs a saved request of this collection with its auth and scripts: const res = await pf.execution.runRequest('Log in')."),
            new("skipRequest", "skipRequest()", "Pre-request scripts: the request isn't sent (later pre-request steps and post-response scripts don't run).", PreBoost: true),
        ],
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


    readonly record struct Candidate(CompletionItem Item, bool Boost);

    /// <summary>A step of a member chain such as <c>pf.response.json().data[0]</c>; an index step's name is its quoted key or "".</summary>
    readonly record struct Seg(string Name, bool Call, bool Index);

    /// <summary>Type key reached by a chain; for "json", the property path walked into the response body.</summary>
    readonly record struct TypeRef(string Type, string Path = "");

    enum Lex { Code, LineComment, BlockComment, String, Template }

    // ---- Entry point ----

    /// <summary>Ranked suggestions for the caret: members after <c>.</c>, variable or header names inside the first string argument of
    /// <c>pf.environment.get("</c> and friends, variable names after <c>{{</c> in a string, else top-level names and snippets.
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
        var locals = Declared(code, start).Select(n => new Candidate(new(n, CompletionKind.Local, n, n.Length, null, "Declared in this script"), true));
        var globals = Members("global", ctx).Select(m => new Candidate(ToItem(m, callFollows), false));
        var snippets = ScriptSnippets.For(ctx.Stage)
            .Select(s => new Candidate(ToItem(s, indent), s.PreBoost && ctx.Stage == ScriptStage.PreRequest));
        return Rank(start, prefix, locals.Concat(globals).Concat(snippets), ctx);
    }

    static readonly string[] Keywords = ["const", "let", "var", "function", "class", "catch", "return", "await", "async", "typeof", "new", "of", "in"];

    /// <summary>
    /// Names the script declares before <paramref name="end"/>: <c>const|let|var</c> names (and the names in a <c>{ a, b: c }</c> or
    /// <c>[a, b]</c> pattern), function and class names, function, arrow and <c>catch</c> parameters. Distinct, in order of appearance.
    /// </summary>
    // NOTE: a lexical scan, not scopes: a name declared inside a closed block is still offered, later declarators of one statement
    // (`let a = 1, b`) and hoisted functions below the caret are not. Upgrade: Acornima's scope analysis if it matters.
    internal static List<string> Declared(char[] code, int end)
    {
        List<string> names = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        void Add(string name)
        {
            if (IsIdentifier(name) && !Keywords.Contains(name) && seen.Add(name)) names.Add(name);
        }
        // Identifiers of a parameter list or pattern between open and close: the bound names, not defaults, keys renamed with ':' or nested values.
        void Pattern(int open, int close)
        {
            var expectName = true;
            for (var i = open + 1; i < close; i++)
            {
                var c = code[i];
                if (c is ',' or '{' or '[') { expectName = true; continue; }
                if (c is '=' or '}' or ']' or ')') { expectName = c != '='; continue; }
                if (c == ':') { expectName = true; continue; }
                if (!IsIdent(c) || !expectName) continue;
                var w = i;
                while (i < close && IsIdent(code[i])) i++;
                var name = new string(code, w, i - w);
                var next = i;
                while (next < close && code[next] is ' ' or '\t' or '\n' or '\n') next++;
                if (next >= close || code[next] != ':') Add(name); // { key: name } binds name
                i--;
                expectName = false;
            }
        }
        for (var i = 0; i < end; i++)
        {
            if (code[i] == '=' && i + 1 < end && code[i + 1] == '>')
            {
                var b = SkipSpaceBack(code, i);
                if (b > 0 && code[b - 1] == ')')
                {
                    var open = Opening(code, b - 1, '(', ')');
                    if (open >= 0) Pattern(open, b - 1);
                }
                else
                {
                    var w = b;
                    while (w > 0 && IsIdent(code[w - 1])) w--;
                    Add(new string(code, w, b - w));
                }
                continue;
            }
            if (!IsIdent(code[i]) || i > 0 && IsIdent(code[i - 1])) continue;
            var start = i;
            while (i < end && IsIdent(code[i])) i++;
            var word = new string(code, start, i - start);
            var j = i;
            while (j < end && code[j] is ' ' or '\t' or '\n' or '\n') j++;
            i--;
            if (j >= end) break;
            switch (word)
            {
                case "const" or "let" or "var" or "class":
                    if (code[j] is '{' or '[' && word != "class") Pattern(j, Closing(code, j, end));
                    else Add(WordAt(code, j, end));
                    break;
                case "function":
                    if (code[j] == '*') j++;
                    while (j < end && code[j] is ' ' or '\t') j++;
                    var fn = WordAt(code, j, end);
                    Add(fn);
                    j += fn.Length;
                    while (j < end && code[j] is ' ' or '\t') j++;
                    if (j < end && code[j] == '(') Pattern(j, Closing(code, j, end));
                    break;
                case "catch" when code[j] == '(':
                    Pattern(j, Closing(code, j, end));
                    break;
            }
        }
        return names;
    }

    static string WordAt(char[] code, int at, int end)
    {
        var e = at;
        while (e < end && IsIdent(code[e])) e++;
        return new string(code, at, e - at);
    }

    /// <summary>The bracket closing the one at <paramref name="open"/>, or <paramref name="end"/> when it isn't closed yet.</summary>
    static int Closing(char[] code, int open, int end)
    {
        var depth = 0;
        for (var i = open; i < end; i++)
            if (code[i] is '(' or '[' or '{') depth++;
            else if (code[i] is ')' or ']' or '}' && --depth == 0) return i;
        return end;
    }

    /// <summary>
    /// <c>{{variable}}</c> suggestions for any text field (URL, header, body, auth): the name being typed after an open <c>{{</c>,
    /// else (Ctrl+Space anywhere) a new <c>{{name}}</c> at the caret. Same names, fake data and <c>infra.</c> submenu as scripts.
    /// </summary>
    public static CompletionResult CompleteVariable(string text, int caret, CompletionContext ctx)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var before = text.AsSpan(0, caret);
        var open = before.LastIndexOf("{{");
        var typed = open < 0 ? "" : before[(open + 2)..].ToString();
        var inside = open >= 0 && !typed.Contains("}}", StringComparison.Ordinal) && typed.AsSpan().IndexOfAny(" \t\r\n\"'`") < 0;
        var close = text.AsSpan(caret).StartsWith("}}") ? "" : "}}";
        var all = Grouped(AllVariables(ctx), inside ? typed : "", close, CompletionKind.Variable)
            .Concat(FakeData.All.Select(g => new Candidate(new(g.Name, CompletionKind.Variable, g.Name + close, g.Name.Length,
                g.Args.Length > 0 ? g.Name + " " + g.Args : null, $"{g.Description} ({g.Category})"), false)));
        var result = inside ? Rank(open + 2, typed, all, ctx) : Rank(caret, "", all, ctx);
        // The caret ends after the closing braces (a field goes on after the variable); a fresh one also gets the opening braces.
        return result with
        {
            Items = [.. result.Items.Select(i => inside ? i with { Caret = i.Insert.Length } : i with { Insert = "{{" + i.Insert, Caret = i.Insert.Length + 2 })],
        };
    }

    static CompletionResult InString(string script, char[] code, int caret, int stringStart, CompletionContext ctx)
    {
        var text = script.AsSpan(stringStart, caret - stringStart);
        var open = text.LastIndexOf("{{");
        if (open >= 0 && text[(open + 2)..].IndexOf("}}") < 0 && text[(open + 2)..].IndexOfAny(" \t\r\n\"'`") < 0)
        {
            var close = script.AsSpan(caret).StartsWith("}}") ? "" : "}}";
            var typed = text[(open + 2)..].ToString();
            var all = Grouped(AllVariables(ctx), typed, close, CompletionKind.Variable)
                .Concat(FakeData.All.Select(g => new Candidate(new(g.Name, CompletionKind.Variable, g.Name + close, g.Name.Length,
                    g.Args.Length > 0 ? g.Name + " " + g.Args : null, $"{g.Description} ({g.Category})"), false)));
            return Rank(stringStart + open + 2, typed, all, ctx);
        }

        // The first argument of a call: name("…
        var paren = SkipSpaceBack(code, stringStart - 1);
        if (paren == 0 || code[paren - 1] != '(') return CompletionResult.Empty;
        if (IsRequireCall(code, paren - 1))
        {
            // Flat (no '.' groups): a module path may hold dots. Library modules first, then the bundled libraries.
            var modules = ctx.Modules.Order(StringComparer.OrdinalIgnoreCase).Select(m => (Name: m, Doc: "Script library module (scripts/)"))
                .Concat(BundledModules.Select(b => (b.Name, Doc: b.Scope)))
                .Select(m => new Candidate(new(m.Name, CompletionKind.Variable, m.Name, m.Name.Length, null, m.Doc), false));
            return Rank(stringStart, text.ToString(), modules, ctx);
        }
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
            ("pfTools", "run" or "result" or "options") => Tools.ToolCatalog.All.Where(t => t.Live).Select(t => (t.Id, $"{t.Name} · {t.Category}")),
            _ => [],
        };
        var kind = type.Type is "responseHeaders" or "responseHave" ? CompletionKind.Header : CompletionKind.Variable;
        var items = Grouped(names.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase), text.ToString(), "", kind);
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

    /// <summary>The member chain ending just before <paramref name="end"/> (e.g. <c>pf.expect(x).to</c>), or null when there is none.</summary>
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
    // NOTE: one-line initializers only, no destructuring or callback parameters (sendRequest's res). Enough for `const json = pf.response.json()`.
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

    static CompletionItem ToItem(ScriptSnippet s, string indent)
    {
        var (text, caret) = ScriptSnippets.Expand(s, indent);
        return new(s.Label, CompletionKind.Snippet, text, caret, s.Body.ReplaceLineEndings("\n").Replace("$0", "", StringComparison.Ordinal), s.Doc);
    }

    const string InfraHead = "infra.";

    /// <summary>
    /// <paramref name="names"/> as suggestions for <paramref name="typed"/>, with the inventory's values (<c>infra.&lt;item&gt;.&lt;field&gt;</c>,
    /// dozens per device) as a submenu: one <c>infra.</c> entry, then one per item, then its fields, a level per dot typed.
    /// Leaves end with <paramref name="close"/>; other names are listed as they are.
    /// </summary>
    static IEnumerable<Candidate> Grouped(IEnumerable<(string Name, string Scope)> names, string typed, string close, CompletionKind kind)
    {
        var head = typed[..(typed.LastIndexOf('.') + 1)];
        var inInfra = head.StartsWith(InfraHead, StringComparison.Ordinal);
        Dictionary<string, int> groups = new(StringComparer.Ordinal);
        foreach (var (name, scope) in names)
        {
            if (!name.StartsWith(InfraHead, StringComparison.Ordinal))
            {
                yield return new(new(name, kind, name + close, name.Length, null, scope), false);
                continue;
            }
            string group;
            if (!inInfra) group = InfraHead;
            else if (!name.StartsWith(head, StringComparison.Ordinal)) continue;
            else if (name.IndexOf('.', head.Length) is var dot and >= 0) group = name[..(dot + 1)];
            else
            {
                yield return new(new(name, kind, name + close, name.Length, null, "Infrastructure inventory"), false);
                continue;
            }
            groups[group] = groups.GetValueOrDefault(group) + 1;
        }
        foreach (var (group, count) in groups)
            yield return new(new(group, kind, group, group.Length, null, $"Infrastructure inventory · {count} value{(count == 1 ? "" : "s")}") { Reopens = true }, false);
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
            yield return new(new(name, CompletionKind.JsonPath, name, name.Length, null, "pf.response.json()." + p), false);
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

    /// <summary>What <c>require</c> loads besides the library (<see cref="ScriptLibraries"/>).</summary>
    static readonly (string Name, string Scope)[] BundledModules =
        [("crypto-js", "Bundled library: CryptoJS"), ("lodash", "Bundled library: lodash (_)"), ("moment", "Bundled library: dates"),
         ("uuid", "Bundled library: UUIDs"), ("atob", "Bundled: Base64 decode"), ("btoa", "Bundled: Base64 encode")];

    /// <summary>Whether the call whose '(' is at <paramref name="paren"/> is a bare <c>require(</c> (not <c>x.require(</c>).</summary>
    static bool IsRequireCall(char[] code, int paren)
    {
        var end = SkipSpaceBack(code, paren);
        const string name = "require";
        var start = end - name.Length;
        if (start < 0 || !code.AsSpan(start, name.Length).SequenceEqual(name)) return false;
        var before = SkipSpaceBack(code, start);
        return start == 0 || !IsIdent(code[start - 1]) && (before == 0 || code[before - 1] != '.');
    }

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
