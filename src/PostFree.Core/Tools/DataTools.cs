using System.Globalization;
using System.Text.Json;
using PostFree.Core.Text;

namespace PostFree.Core.Tools;

/// <summary>The Data tools (JSON formatting, conversion to and from YAML, XML, CSV and query strings, JSONPath, schemas, type
/// generation, structural diff) and the Text tools (regex, diff, case, lines, statistics, escaping).</summary>
public static class DataTools
{
    /// <summary>Inputs above this many characters are refused with a message, not worked on.</summary>
    // NOTE: a fixed cap keeps a pasted log file from pinning a core while the user types; stream large inputs if needed.
    public const int MaxInput = 10 * 1024 * 1024;

    internal static ToolResult TooLarge() => ToolResult.Fail($"The input is over {MaxInput / 1024 / 1024} MB.");

    const string DataCategory = "Data", TextCategory = "Text";
    static readonly ToolOption Delimiter = ToolOption.Choice("delimiter", "Delimiter", ",", ";", "Tab", "|");
    static readonly ToolOption Brackets = ToolOption.Flag("brackets", "Nested keys as a[b]=1", on: true);

    public static IReadOnlyList<DevTool> All { get; } =
    [
        Json("data-json-format", "JSON format", "Pretty-print, minify or sort JSON; escape text as a JSON string or unescape one.",
            [ToolOption.Choice("mode", "Mode", "Pretty", "Minify", "Escape as string", "Unescape string"),
             ToolOption.Choice("indent", "Indent", "2 spaces", "4 spaces", "Tab"), ToolOption.Flag("sort", "Sort keys")],
            (input, args) => ToolResult.Text(args["mode"] switch
            {
                "Escape as string" => Converters.Quote(input),
                "Unescape string" => Converters.Unquote(input),
                "Minify" => Converters.Format(input, 0, sort: args.Flag("sort")),
                _ => args["indent"] switch
                {
                    "Tab" => Converters.Format(input, 1, '\t', args.Flag("sort")),
                    "4 spaces" => Converters.Format(input, 4, sort: args.Flag("sort")),
                    _ => Converters.Format(input, 2, sort: args.Flag("sort")),
                },
            })) with { Detect = s => First(s) is '{' or '[', Keywords = "json pretty print beautify minify format sort keys escape stringify", InputHint = "Paste JSON" },

        Json("data-json-yaml", "JSON to YAML", "Convert JSON to YAML, keeping key order.", [],
            (input, _) => ToolResult.Text(Converters.JsonToYaml(input))) with { Keywords = "json yaml yml convert", InputHint = "Paste JSON" },

        Json("data-yaml-json", "YAML to JSON", "Convert YAML to JSON, keeping key order; a multi-document stream becomes an array.", [],
            (input, _) => ToolResult.Text(Converters.YamlToJson(input)))
            with { Detect = s => s.StartsWith("---", StringComparison.Ordinal) && (s.Length == 3 || s[3] is '\n' or '\r' or ' ') || s.StartsWith("%YAML", StringComparison.Ordinal), Keywords = "yaml yml json convert", InputHint = "Paste YAML" },

        Json("data-json-xml", "JSON to XML", "Convert JSON to XML: @name keys are attributes, #text the text, arrays repeat their element.",
            [new("root", "Root element", Placeholder: "auto")],
            (input, args) => ToolResult.Text(Converters.JsonToXml(input, args["root"]))) with { Keywords = "json xml convert", InputHint = "Paste JSON" },

        Json("data-xml-json", "XML to JSON", "Convert XML to JSON: attributes as @name, text as #text, repeated elements as arrays.", [],
            (input, _) => ToolResult.Text(Converters.XmlToJson(input)))
            with { Detect = s => s.AsSpan().TrimStart().StartsWith("<?xml", StringComparison.Ordinal), Keywords = "xml json convert", InputHint = "Paste XML" },

        Json("data-json-csv", "JSON to CSV", "Convert an array of objects to CSV rows; nested objects become dotted columns.", [Delimiter],
            (input, args) => ToolResult.Text(Converters.JsonToCsv(input, Converters.Delimiter(args["delimiter"]))))
            with { Keywords = "json csv tsv spreadsheet excel convert table", InputHint = "Paste a JSON array of objects" },

        Json("data-csv-json", "CSV to JSON", "Convert CSV (RFC 4180) to a JSON array of objects.",
            [Delimiter, ToolOption.Flag("header", "First row is the header", on: true), ToolOption.Flag("nested", "Dotted headers to nested objects", on: true),
             ToolOption.Flag("infer", "Detect numbers, booleans and null", on: true)],
            (input, args) => ToolResult.Text(Converters.CsvToJson(input, Converters.Delimiter(args["delimiter"]), args.Flag("header"), args.Flag("nested"), args.Flag("infer"))))
            with { Keywords = "csv tsv json spreadsheet excel convert table", InputHint = "Paste CSV" },

        Json("data-json-query", "JSON to query string", "Build a URL query string from a JSON object.", [Brackets],
            (input, args) => ToolResult.Text(Converters.JsonToQuery(input, args.Flag("brackets")))) with { Keywords = "json query string url params form urlencoded", InputHint = "Paste a JSON object" },

        Json("data-query-json", "Query string to JSON", "Parse a URL query string (or a whole URL) into a JSON object.", [Brackets],
            (input, args) => ToolResult.Text(Converters.QueryToJson(input, args.Flag("brackets"))))
            with { Detect = s => s.StartsWith('?') && s.Contains('='), Keywords = "query string url params form urlencoded json parse", InputHint = "Paste a query string: a=1&b=2" },

        Json("data-jsonpath", "JSONPath", "Evaluate a JSONPath (RFC 9535) query against JSON.",
            [new("path", "JSONPath", Default: "$", Placeholder: "$.items[?@.price < 10].name")],
            (input, args) => ToolResult.Text(JsonFilter.Apply(input, args["path"]))) with { Keywords = "jsonpath json path query filter select", InputHint = "Paste JSON" },

        Json("data-json-schema", "JSON Schema", "Infer a JSON Schema from a sample, or validate JSON against a schema.",
            [ToolOption.Choice("mode", "Mode", "Infer", "Validate"), new("schema", "Schema (to validate against)", ToolOptionKind.Multiline, Placeholder: "Paste a JSON Schema")],
            Schema) with { Keywords = "json schema infer generate validate draft 2020-12", InputHint = "Paste JSON" },

        Json("data-json-types", "JSON to types", "Generate types from a JSON sample: TypeScript, C#, Go, Python, Java, Kotlin, Rust or JSON Schema.",
            [new("lang", "Language", ToolOptionKind.Choice, TypeGenerator.Languages[0], TypeGenerator.Languages), new("root", "Root type", Default: "Root"),
             ToolOption.Flag("optional", "Detect optional and nullable fields", on: true), ToolOption.Flag("ints", "Whole numbers as integers", on: true),
             ToolOption.Choice("python", "Python style", "dataclass", "TypedDict")],
            (input, args) =>
            {
                using var doc = Converters.Parse(input);
                return ToolResult.Text(TypeGenerator.Generate(doc.RootElement, args.Get("lang", "TypeScript"), args.Get("root", "Root"),
                    args.Flag("optional"), args.Flag("ints"), args["python"] == "TypedDict"));
            }) with { Keywords = "json types typescript interface csharp c# record go struct python dataclass typeddict java kotlin rust serde quicktype model class", InputHint = "Paste a JSON sample" },

        Json("data-json-diff", "JSON diff", "Compare two JSON documents structurally: added, removed and changed paths.",
            [new("other", "Second JSON", ToolOptionKind.Multiline, Placeholder: "Paste the JSON to compare with")],
            (input, args) => args["other"].Length > MaxInput ? TooLarge() : Converters.DiffResult(input, args["other"]))
            with { Chainable = false, Keywords = "json diff compare structural changes", InputHint = "Paste the first JSON" },

        Tool("text-regex", TextCategory, "Regex tester", "Test a .NET regular expression: matches with their groups, or the text with replacements.",
            [new("pattern", "Pattern", Placeholder: @"(?<year>\d{4})-(\d{2})"), new("flags", "Flags", Placeholder: "i m s x n"),
             ToolOption.Choice("mode", "Mode", "Matches", "Replace"), new("replacement", "Replacement", ToolOptionKind.Multiline, Placeholder: "$1, ${name}")],
            TextTools.Match) with { Keywords = "regex regexp regular expression match replace test groups", InputHint = "Text to match" },

        Tool("text-diff", TextCategory, "Text diff", "Line diff of two texts as a unified diff.",
            [new("other", "Second text", ToolOptionKind.Multiline, Placeholder: "Paste the text to compare with"), ToolOption.Flag("ignoreWhitespace", "Ignore whitespace")],
            TextTools.Diff) with { Keywords = "diff compare text lines unified patch changes", InputHint = "Paste the first text" },

        Tool("text-case", TextCategory, "Case converter", "Convert identifiers or phrases between camelCase, snake_case, kebab-case, Title Case and more, one per line.",
            [new("case", "Case", ToolOptionKind.Choice, TextTools.Cases[0], TextTools.Cases)],
            (input, args) => ToolResult.Text(TextTools.ToCase(input, args.Get("case", "camelCase"))))
            with { Keywords = "case camel pascal snake kebab screaming constant title sentence upper lower dot path convert", InputHint = "Text or identifiers, one per line" },

        Tool("text-lines", TextCategory, "Line tools", "Sort, dedupe, reverse, shuffle, trim, number, join or split lines.",
            [new("op", "Operation", ToolOptionKind.Choice, TextTools.LineOps[0], TextTools.LineOps), ToolOption.Choice("order", "Order", "Ascending", "Descending"),
             ToolOption.Choice("compare", "Compare", "Text", "Natural", "Numeric", "Ignore case"), new("separator", "Separator (join, split)", Default: ", ", Placeholder: @", or \n or \t")],
            TextTools.Lines) with { Keywords = "lines sort dedupe unique distinct reverse shuffle trim empty number join split natural", InputHint = "One item per line" },

        Tool("text-stats", TextCategory, "Text statistics", "Count characters, graphemes, words, lines and bytes; the most common words and reading time.", [],
            (input, _) => TextTools.Stats(input)) with { Chainable = false, Keywords = "count characters words lines bytes length statistics reading time graphemes", InputHint = "Paste text" },

        Tool("text-escape", TextCategory, "String escape", "Escape or unescape text for C#, Java and JavaScript strings, SQL, shell, PowerShell, CSV, regex or XML/HTML.",
            [new("lang", "Language", ToolOptionKind.Choice, TextTools.EscapeLanguages[0], TextTools.EscapeLanguages), ToolOption.Choice("mode", "Mode", "Escape", "Unescape")],
            TextTools.Escape) with { Keywords = "escape unescape string literal quote sql shell bash powershell csv regex xml html attribute backslash", InputHint = "Text to escape" },
    ];

    /// <summary>A tool with the input size cap.</summary>
    static DevTool Tool(string id, string category, string name, string description, IReadOnlyList<ToolOption> options, Func<string, ToolArgs, ToolResult> run) =>
        DevTool.Sync(id, category, name, description, options, (input, args) => input.Length > MaxInput ? TooLarge() : run(input, args));

    /// <summary>A Data tool: as <see cref="Tool"/>, and blank input gives a blank output rather than a parse error.</summary>
    static DevTool Json(string id, string name, string description, IReadOnlyList<ToolOption> options, Func<string, ToolArgs, ToolResult> run) =>
        Tool(id, DataCategory, name, description, options, (input, args) => string.IsNullOrWhiteSpace(input) ? ToolResult.Text("") : run(input, args));

    /// <summary>The first character that isn't whitespace or a BOM, looking at a short prefix only.</summary>
    static char First(string s)
    {
        foreach (var c in s.AsSpan(0, Math.Min(s.Length, 1024)))
            if (!char.IsWhiteSpace(c) && c != (char)0xFEFF) return c;
        return '\0';
    }

    static ToolResult Schema(string input, ToolArgs args)
    {
        using var doc = Converters.Parse(input);
        if (args["mode"] != "Validate") return ToolResult.Text(JsonSchemaInference.Infer(doc.RootElement));

        var schemaText = args["schema"];
        if (string.IsNullOrWhiteSpace(schemaText)) return ToolResult.Fail("Paste the schema to validate against into the Schema field.");
        if (schemaText.Length > MaxInput) return TooLarge();
        JsonDocument schema;
        try { schema = Converters.Parse(schemaText); }
        catch (JsonException ex) { return ToolResult.Fail("The schema is not valid JSON: " + ex.Message); }
        using (schema)
        {
            var errors = JsonSchemaValidator.Validate(schema.RootElement, doc.RootElement, max: 1_000);
            if (errors.Count == 0) return new("Valid: the JSON matches the schema.", [new("Result", "Valid")]);
            var header = errors.Count == 1 ? "1 error" : $"{errors.Count.ToString(CultureInfo.InvariantCulture)} errors";
            return new(header + "\n" + string.Join('\n', errors), [.. errors.Select(e => new KeyValuePair<string, string>(e.Path, e.Message))]);
        }
    }
}
