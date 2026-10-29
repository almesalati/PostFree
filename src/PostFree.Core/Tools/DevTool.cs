namespace PostFree.Core.Tools;

/// <summary>How a <see cref="ToolOption"/> is edited: a pick list, one line, a second text area, or a switch.</summary>
public enum ToolOptionKind { Choice, Text, Multiline, Flag }

/// <summary>
/// One setting of a tool, shown next to its input. Values reach <see cref="DevTool.Run"/> as strings keyed by <see cref="Key"/>:
/// a choice gives one of <see cref="Choices"/>, a flag "true" or "false". <see cref="Secret"/> masks the field (keys, passwords).
/// </summary>
public sealed record ToolOption(string Key, string Label, ToolOptionKind Kind = ToolOptionKind.Text, string Default = "",
    IReadOnlyList<string>? Choices = null, string? Placeholder = null, bool Secret = false)
{
    public static ToolOption Choice(string key, string label, params string[] choices) => new(key, label, ToolOptionKind.Choice, choices[0], choices);
    public static ToolOption Flag(string key, string label, bool on = false) => new(key, label, ToolOptionKind.Flag, on ? "true" : "false");
}

/// <summary>A tool's result: the main text output, and optional labelled fields shown as a table (a certificate's subject,
/// a URL's parts). <see cref="Error"/> set means it failed; the window shows it instead of the output.</summary>
public sealed record ToolResult(string Output, IReadOnlyList<KeyValuePair<string, string>>? Fields = null, string? Error = null)
{
    public static ToolResult Fail(string error) => new("", null, error);
    public static ToolResult Text(string output) => new(output);
}

/// <summary>Option values by key, with typed reads that fall back to the option's default.</summary>
public sealed class ToolArgs(IReadOnlyDictionary<string, string> values)
{
    public static readonly ToolArgs Empty = new(new Dictionary<string, string>());
    public string this[string key] => values.TryGetValue(key, out var v) ? v : "";
    public string Get(string key, string fallback = "") => values.TryGetValue(key, out var v) && v.Length > 0 ? v : fallback;
    public bool Flag(string key) => values.TryGetValue(key, out var v) && v == "true";
    public int Int(string key, int fallback) => values.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : fallback;
}

/// <summary>
/// A developer tool of the Tools window: text in, <see cref="ToolResult"/> out. <see cref="Run"/> is called off the UI thread
/// with the input and option values, as the user types (debounced) unless <see cref="Live"/> is false (network tools, key
/// generation: those run on a button). It must not throw for bad input: return <see cref="ToolResult.Fail"/> with a readable
/// message. Text-to-text tools (<see cref="Chainable"/>) can be steps of a recipe, each step's output the next one's input.
/// <see cref="Detect"/> recognizes input this tool is the natural choice for (a JWT, a PEM certificate, an otpauth:// URI) for
/// the window's smart paste; keep it cheap (prefix or shape checks, no full parse of large text).
/// </summary>
public sealed record DevTool(string Id, string Category, string Name, string Description, IReadOnlyList<ToolOption> Options,
    Func<string, ToolArgs, CancellationToken, Task<ToolResult>> Run)
{
    public bool Live { get; init; } = true;
    public bool Chainable { get; init; } = true;
    /// <summary>Placeholder for the input box ("Paste a JWT").</summary>
    public string InputHint { get; init; } = "";
    /// <summary>Tool needs no input (generators: UUIDs, passwords, lorem ipsum).</summary>
    public bool NoInput { get; init; }
    public Func<string, bool>? Detect { get; init; }
    /// <summary>Search words besides the name ("base64 b64 atob").</summary>
    public string Keywords { get; init; } = "";

    /// <summary>A synchronous tool; exceptions of the kinds bad input causes become <see cref="ToolResult.Fail"/>.</summary>
    public static DevTool Sync(string id, string category, string name, string description, IReadOnlyList<ToolOption> options, Func<string, ToolArgs, ToolResult> run) =>
        new(id, category, name, description, options, (input, args, _) => Task.FromResult(Guard(() => run(input, args))));

    /// <summary>Runs <paramref name="run"/>, turning bad-input exceptions into a failed result.</summary>
    public static ToolResult Guard(Func<ToolResult> run)
    {
        try { return run(); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or System.Security.Cryptography.CryptographicException
            or InvalidOperationException or NotSupportedException or PlatformNotSupportedException or System.Text.Json.JsonException
            or System.Xml.XmlException or OverflowException or InvalidDataException or IOException or UriFormatException)
        {
            return ToolResult.Fail(ex.Message);
        }
    }
}
