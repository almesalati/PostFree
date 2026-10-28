using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PostFree.Core.Text;

/// <summary>One way an instance doesn't match a schema: where (JSONPath, e.g. <c>$.users[1].id</c>) and why.</summary>
public sealed record SchemaError(string Path, string Message)
{
    public override string ToString() => $"{Path}: {Message}";
}

/// <summary>
/// JSON Schema validation (draft 2020-12 and the draft-04/07 forms APIs still use, plus OpenAPI 3.0's <c>nullable</c>):
/// type, enum, const, properties, required, additionalProperties, patternProperties, propertyNames, min/maxProperties,
/// items (schema or draft-07 tuple), prefixItems, contains, min/maxItems, uniqueItems, min/maxLength, pattern, format
/// (date-time, date, time, email, uri, uuid, ipv4, ipv6, hostname), minimum/maximum and their exclusive forms, multipleOf,
/// allOf, anyOf, oneOf, not, if/then/else, dependentRequired, boolean schemas and local <c>$ref</c> (<c>#/$defs/…</c>,
/// <c>#/definitions/…</c>, <c>#/components/schemas/…</c>).
/// </summary>
/// <remarks>
/// NOTE: no remote <c>$ref</c>, <c>$dynamicRef</c>, <c>unevaluatedProperties</c>/<c>unevaluatedItems</c> or <c>$anchor</c>:
/// those keywords are ignored (the instance passes them). Add them if real API schemas need them.
/// </remarks>
public static partial class JsonSchemaValidator
{
    const int MaxDepth = 64;

    /// <summary>The ways <paramref name="instance"/> fails <paramref name="schema"/>, up to <paramref name="max"/>; empty when it matches.</summary>
    /// <param name="skip">Values that match any schema: placeholders standing in for a value not known yet.</param>
    public static IReadOnlyList<SchemaError> Validate(JsonElement schema, JsonElement instance, int max = 100, Func<JsonElement, bool>? skip = null)
    {
        var errors = new List<SchemaError>();
        new Run(schema, errors, max, skip).Check(schema, instance, "$", 0);
        return errors;
    }

    sealed class Run(JsonElement root, List<SchemaError> errors, int max, Func<JsonElement, bool>? skip)
    {
        bool Full => errors.Count >= max;
        int Count => errors.Count;

        void Fail(string path, string message)
        {
            if (!Full) errors.Add(new(path, message));
        }

        /// <summary>Whether <paramref name="instance"/> matches, without reporting (anyOf, oneOf, not, if).</summary>
        bool Matches(JsonElement schema, JsonElement instance, string path, int depth)
        {
            var probe = new Run(root, [], 1, skip);
            probe.Check(schema, instance, path, depth);
            return probe.Count == 0;
        }

        public void Check(JsonElement schema, JsonElement instance, string path, int depth)
        {
            if (Full || skip?.Invoke(instance) == true) return;
            if (depth > MaxDepth) { Fail(path, "schema nests too deep (a $ref cycle?)"); return; }
            if (schema.ValueKind == JsonValueKind.False) { Fail(path, "no value is allowed here"); return; }
            if (schema.ValueKind != JsonValueKind.Object) return; // true, or not a schema

            if (Prop(schema, "$ref") is { ValueKind: JsonValueKind.String } reference)
            {
                if (Resolve(reference.GetString()!) is { } target) Check(target, instance, path, depth + 1);
                else Fail(path, $"can't resolve $ref {reference.GetString()}");
                // Draft 2019+ applies the siblings of $ref too; earlier drafts ignore them. Applying them is the stricter reading.
            }

            if (instance.ValueKind == JsonValueKind.Null && Prop(schema, "nullable") is { ValueKind: JsonValueKind.True }) return;
            if (Prop(schema, "type") is { } type && !TypeMatches(type, instance))
            {
                Fail(path, $"expected {Describe(type)}, got {KindOf(instance)}");
                return; // the rest would only repeat it
            }
            if (Prop(schema, "enum") is { ValueKind: JsonValueKind.Array } choices && !choices.EnumerateArray().Any(c => JsonElement.DeepEquals(c, instance)))
                Fail(path, $"must be one of {Short(choices)}");
            if (Prop(schema, "const") is { } constant && !JsonElement.DeepEquals(constant, instance))
                Fail(path, $"must be {Short(constant)}");

            switch (instance.ValueKind)
            {
                case JsonValueKind.Object: CheckObject(schema, instance, path, depth); break;
                case JsonValueKind.Array: CheckArray(schema, instance, path, depth); break;
                case JsonValueKind.String: CheckString(schema, instance.GetString()!, path); break;
                case JsonValueKind.Number: CheckNumber(schema, instance, path); break;
            }

            if (Prop(schema, "allOf") is { ValueKind: JsonValueKind.Array } all)
                foreach (var s in all.EnumerateArray()) Check(s, instance, path, depth + 1);
            if (Prop(schema, "anyOf") is { ValueKind: JsonValueKind.Array } any && !any.EnumerateArray().Any(s => Matches(s, instance, path, depth + 1)))
                Fail(path, "matches none of the anyOf schemas");
            if (Prop(schema, "oneOf") is { ValueKind: JsonValueKind.Array } one)
            {
                var count = one.EnumerateArray().Count(s => Matches(s, instance, path, depth + 1));
                if (count != 1) Fail(path, count == 0 ? "matches none of the oneOf schemas" : $"matches {count} of the oneOf schemas (must match exactly one)");
            }
            if (Prop(schema, "not") is { } not && Matches(not, instance, path, depth + 1))
                Fail(path, "must not match the \"not\" schema");
            if (Prop(schema, "if") is { } condition)
            {
                var branch = Matches(condition, instance, path, depth + 1) ? Prop(schema, "then") : Prop(schema, "else");
                if (branch is { } b) Check(b, instance, path, depth + 1);
            }
        }

        void CheckObject(JsonElement schema, JsonElement instance, string path, int depth)
        {
            var count = 0;
            if (Prop(schema, "required") is { ValueKind: JsonValueKind.Array } required)
                foreach (var name in required.EnumerateArray())
                    if (name.ValueKind == JsonValueKind.String && !instance.TryGetProperty(name.GetString()!, out _))
                        Fail(Child(path, name.GetString()!), "is required but missing");
            if (Prop(schema, "dependentRequired") is { ValueKind: JsonValueKind.Object } dependent)
                foreach (var rule in dependent.EnumerateObject())
                    if (instance.TryGetProperty(rule.Name, out _) && rule.Value.ValueKind == JsonValueKind.Array)
                        foreach (var name in rule.Value.EnumerateArray())
                            if (name.ValueKind == JsonValueKind.String && !instance.TryGetProperty(name.GetString()!, out _))
                                Fail(Child(path, name.GetString()!), $"is required when \"{rule.Name}\" is present");

            var properties = Prop(schema, "properties") is { ValueKind: JsonValueKind.Object } p ? p : (JsonElement?)null;
            var patterns = Prop(schema, "patternProperties") is { ValueKind: JsonValueKind.Object } pp ? pp : (JsonElement?)null;
            var additional = Prop(schema, "additionalProperties");
            var names = Prop(schema, "propertyNames");
            foreach (var property in instance.EnumerateObject())
            {
                count++;
                var at = Child(path, property.Name);
                var known = false;
                if (properties is { } ps && ps.TryGetProperty(property.Name, out var sub))
                {
                    known = true;
                    Check(sub, property.Value, at, depth + 1);
                }
                if (patterns is { } pats)
                    foreach (var pattern in pats.EnumerateObject())
                        if (Pattern(pattern.Name)?.IsMatch(property.Name) == true)
                        {
                            known = true;
                            Check(pattern.Value, property.Value, at, depth + 1);
                        }
                if (!known && additional is { } extra)
                {
                    if (extra.ValueKind == JsonValueKind.False) Fail(at, "is not allowed (additionalProperties is false)");
                    else Check(extra, property.Value, at, depth + 1);
                }
                if (names is { } n)
                {
                    using var nameDoc = JsonDocument.Parse(JsonSerializer.Serialize(property.Name));
                    if (!Matches(n, nameDoc.RootElement, at, depth + 1)) Fail(at, "property name doesn't match propertyNames");
                }
                if (Full) return;
            }
            if (Int(schema, "minProperties") is { } minP && count < minP) Fail(path, $"needs at least {minP} properties, has {count}");
            if (Int(schema, "maxProperties") is { } maxP && count > maxP) Fail(path, $"allows at most {maxP} properties, has {count}");
        }

        void CheckArray(JsonElement schema, JsonElement instance, string path, int depth)
        {
            var length = instance.GetArrayLength();
            if (Int(schema, "minItems") is { } minI && length < minI) Fail(path, $"needs at least {minI} items, has {length}");
            if (Int(schema, "maxItems") is { } maxI && length > maxI) Fail(path, $"allows at most {maxI} items, has {length}");

            // Tuples: prefixItems (2020-12), or items as an array (draft 4-7) with additionalItems for the rest.
            var prefix = Prop(schema, "prefixItems") is { ValueKind: JsonValueKind.Array } pi ? pi
                : Prop(schema, "items") is { ValueKind: JsonValueKind.Array } ti ? ti : (JsonElement?)null;
            var rest = prefix is not null && Prop(schema, "prefixItems") is null ? Prop(schema, "additionalItems") : Prop(schema, "items");
            var prefixLength = prefix?.GetArrayLength() ?? 0;
            var i = 0;
            foreach (var item in instance.EnumerateArray())
            {
                var at = $"{path}[{i}]";
                if (i < prefixLength) Check(prefix!.Value[i], item, at, depth + 1);
                else if (rest is { } r)
                {
                    if (r.ValueKind == JsonValueKind.False) Fail(at, "no more items are allowed");
                    else Check(r, item, at, depth + 1);
                }
                if (Full) return;
                i++;
            }

            if (Prop(schema, "contains") is { } contains)
            {
                var found = instance.EnumerateArray().Count(item => Matches(contains, item, path, depth + 1));
                var minC = Int(schema, "minContains") ?? 1;
                if (found < minC) Fail(path, minC == 1 ? "contains no matching item" : $"contains {found} matching items, needs {minC}");
                if (Int(schema, "maxContains") is { } maxC && found > maxC) Fail(path, $"contains {found} matching items, allows {maxC}");
            }
            if (Prop(schema, "uniqueItems") is { ValueKind: JsonValueKind.True })
            {
                var items = instance.EnumerateArray().ToList();
                for (var a = 0; a < items.Count; a++)
                    for (var b = a + 1; b < items.Count; b++)
                        if (JsonElement.DeepEquals(items[a], items[b]))
                        {
                            Fail($"{path}[{b}]", $"repeats item [{a}] (uniqueItems)");
                            return;
                        }
            }
        }

        void CheckString(JsonElement schema, string value, string path)
        {
            var length = new StringInfo(value).LengthInTextElements;
            if (Int(schema, "minLength") is { } minL && length < minL) Fail(path, $"needs at least {minL} characters, has {length}");
            if (Int(schema, "maxLength") is { } maxL && length > maxL) Fail(path, $"allows at most {maxL} characters, has {length}");
            if (Prop(schema, "pattern") is { ValueKind: JsonValueKind.String } pattern && Pattern(pattern.GetString()!) is { } regex && !regex.IsMatch(value))
                Fail(path, $"doesn't match the pattern {pattern.GetString()}");
            if (Prop(schema, "format") is { ValueKind: JsonValueKind.String } format && !FormatMatches(format.GetString()!, value))
                Fail(path, $"isn't a valid {format.GetString()}");
        }

        void CheckNumber(JsonElement schema, JsonElement instance, string path)
        {
            var value = instance.GetDouble();
            if (Number(schema, "minimum") is { } min)
            {
                var exclusive = Prop(schema, "exclusiveMinimum") is { ValueKind: JsonValueKind.True }; // draft 4: a flag
                if (exclusive ? value <= min : value < min) Fail(path, $"must be {(exclusive ? "greater than" : "at least")} {Num(min)}, is {instance.GetRawText()}");
            }
            if (Number(schema, "maximum") is { } max)
            {
                var exclusive = Prop(schema, "exclusiveMaximum") is { ValueKind: JsonValueKind.True };
                if (exclusive ? value >= max : value > max) Fail(path, $"must be {(exclusive ? "less than" : "at most")} {Num(max)}, is {instance.GetRawText()}");
            }
            if (Number(schema, "exclusiveMinimum") is { } exMin && value <= exMin) Fail(path, $"must be greater than {Num(exMin)}, is {instance.GetRawText()}");
            if (Number(schema, "exclusiveMaximum") is { } exMax && value >= exMax) Fail(path, $"must be less than {Num(exMax)}, is {instance.GetRawText()}");
            if (Number(schema, "multipleOf") is { } step && step > 0)
            {
                var ratio = value / step;
                if (Math.Abs(ratio - Math.Round(ratio)) > 1e-9 * Math.Max(1, Math.Abs(ratio))) Fail(path, $"must be a multiple of {Num(step)}");
            }
        }

        JsonElement? Resolve(string reference)
        {
            if (reference == "#") return root;
            if (!reference.StartsWith("#/", StringComparison.Ordinal)) return null; // NOTE: remote and anchor refs aren't followed
            var e = root;
            foreach (var raw in reference[2..].Split('/'))
            {
                var token = Uri.UnescapeDataString(raw).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(token, out var next)) e = next;
                else if (e.ValueKind == JsonValueKind.Array && int.TryParse(token, CultureInfo.InvariantCulture, out var i) && i >= 0 && i < e.GetArrayLength()) e = e[i];
                else return null;
            }
            return e;
        }
    }

    // ---- Helpers ----

    static JsonElement? Prop(JsonElement schema, string name) => schema.TryGetProperty(name, out var v) ? v : null;

    static int? Int(JsonElement schema, string name) =>
        Prop(schema, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var i) ? i : null;

    static double? Number(JsonElement schema, string name) =>
        Prop(schema, name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;

    static bool TypeMatches(JsonElement type, JsonElement instance) => type.ValueKind switch
    {
        JsonValueKind.String => Is(type.GetString()!, instance),
        JsonValueKind.Array => type.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && Is(t.GetString()!, instance)),
        _ => true,
    };

    static bool Is(string type, JsonElement instance) => type switch
    {
        "object" => instance.ValueKind == JsonValueKind.Object,
        "array" => instance.ValueKind == JsonValueKind.Array,
        "string" => instance.ValueKind == JsonValueKind.String,
        "number" => instance.ValueKind == JsonValueKind.Number,
        "integer" => instance.ValueKind == JsonValueKind.Number && IsInteger(instance),
        "boolean" => instance.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => instance.ValueKind == JsonValueKind.Null,
        _ => true, // unknown type names don't fail
    };

    /// <summary>1, 1.0 and 1e2 are integers; 1.5 isn't.</summary>
    static bool IsInteger(JsonElement number) => number.TryGetInt64(out _) || (number.TryGetDouble(out var d) && Math.Floor(d) == d && !double.IsInfinity(d));

    static string KindOf(JsonElement instance) => instance.ValueKind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => IsInteger(instance) ? "integer" : "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null => "null",
        _ => "nothing",
    };

    static string Describe(JsonElement type) => type.ValueKind == JsonValueKind.Array
        ? string.Join(" or ", type.EnumerateArray().Select(t => t.ToString()))
        : type.ToString();

    static string Short(JsonElement value)
    {
        var text = value.GetRawText();
        return text.Length <= 80 ? text : text[..77] + "…";
    }

    static string Num(double d) => d.ToString(CultureInfo.InvariantCulture);

    static string Child(string path, string name) =>
        IsIdentifier(name) ? $"{path}.{name}" : $"{path}['{name.Replace("'", "\\'", StringComparison.Ordinal)}']";

    static bool IsIdentifier(string name) =>
        name.Length > 0 && (char.IsLetter(name[0]) || name[0] is '_' or '$') && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '$');

    static readonly ConcurrentDictionary<string, Regex?> Patterns = new();

    /// <summary>Compiled once per pattern; null for one .NET can't parse (it is then not checked).</summary>
    static Regex? Pattern(string pattern) => Patterns.GetOrAdd(pattern, p =>
    {
        try { return new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
        catch (ArgumentException) { return null; }
    });

    /// <summary>Whether <paramref name="value"/> is a valid <paramref name="format"/>; true for formats not checked.</summary>
    internal static bool FormatMatches(string format, string value)
    {
        try
        {
            return format switch
            {
                "date-time" => DateTimeOffset.TryParseExact(value.ToUpperInvariant(), ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                "date" => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                "time" => TimeRegex().IsMatch(value),
                "email" => EmailRegex().IsMatch(value),
                "uri" => Uri.TryCreate(value, UriKind.Absolute, out _),
                "uri-reference" => Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out _),
                "uuid" => Guid.TryParseExact(value, "D", out _),
                "ipv4" => IPAddress.TryParse(value, out var v4) && v4.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && value.Count(c => c == '.') == 3,
                "ipv6" => IPAddress.TryParse(value, out var v6) && v6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6,
                "hostname" => Uri.CheckHostName(value) is UriHostNameType.Dns && value.Length <= 253,
                _ => true, // unknown formats are annotations only
            };
        }
        catch (RegexMatchTimeoutException) { return true; }
    }

    [GeneratedRegex(@"^\d{2}:\d{2}:\d{2}(\.\d+)?([Zz]|[+-]\d{2}:\d{2})?$")]
    private static partial Regex TimeRegex();

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailRegex();
}
