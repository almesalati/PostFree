using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PostFree.Core.Plugins;

/// <summary>The <c>plugin.json</c> at the root of a plugin. Read with <see cref="Parse"/>, which validates it.
/// Setters rather than init: source-generated JSON replaces an absent init property's default with null.</summary>
public sealed record PluginManifest
{
    public const string FileName = "plugin.json";

    /// <summary>Reverse-DNS, lower case, such as <c>com.example.hello</c>. It names a folder.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>major.minor.patch with an optional -prerelease. It names a folder.</summary>
    public string Version { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>The contract version the plugin was built against, major.minor.</summary>
    public string ApiVersion { get; set; } = "";
    /// <summary>The entry assembly's file name, at the plugin's root, with its deps file beside it.</summary>
    public string EntryAssembly { get; set; } = "";
    /// <summary>The full name of the type that implements <c>IPlugin</c>.</summary>
    public string EntryType { get; set; } = "";
    public PluginContributions Contributions { get; set; } = new();
    /// <summary>What it may do with the open workspace: <see cref="PluginPermissions"/>.</summary>
    public IReadOnlyList<string> Permissions { get; set; } = [];

    /// <summary>Parses and validates UTF-8 JSON. Never throws for bad input. Unknown properties are ignored, so a newer manifest still parses.</summary>
    public static PluginManifestResult Parse(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.StartsWith("﻿"u8)) utf8Json = utf8Json[3..];
        PluginManifest? manifest;
        try { manifest = JsonSerializer.Deserialize(utf8Json, PluginJsonContext.Default.PluginManifest); }
        catch (JsonException ex) { return new(null, [new(FileName, "Not valid JSON: " + ex.Message)]); }
        if (manifest is null) return new(null, [new(FileName, "Must be a JSON object.")]);
        var errors = PluginManifestValidator.Validate(manifest);
        return errors.Count == 0 ? new(manifest, []) : new(null, errors);
    }
}

/// <summary>The names <c>permissions</c> takes. They gate the contract and tell the user what to expect; they are not a sandbox.</summary>
public static class PluginPermissions
{
    /// <summary>List, send and add requests.</summary>
    public const string Requests = "requests";
    /// <summary>Read and set variables, secrets included.</summary>
    public const string Variables = "variables";
}

public sealed record PluginContributions
{
    public IReadOnlyList<PluginCommandContribution> Commands { get; set; } = [];
    public IReadOnlyList<PluginContribution> Panes { get; set; } = [];
    public IReadOnlyList<PluginContribution> Documents { get; set; } = [];
    public IReadOnlyList<PluginContribution> OptionsPages { get; set; } = [];
    public IReadOnlyList<PluginContribution> HostActions { get; set; } = [];
    public IReadOnlyList<PluginRequestHookContribution> RequestHooks { get; set; } = [];
    public IReadOnlyList<PluginImporterContribution> Importers { get; set; } = [];
    public IReadOnlyList<PluginStatusBarContribution> StatusBarItems { get; set; } = [];
    public IReadOnlyList<PluginContribution> RequestMenuItems { get; set; } = [];
    public IReadOnlyList<PluginResponseViewerContribution> ResponseViewers { get; set; } = [];

    public IReadOnlyList<PluginMcpToolContribution> McpTools { get; set; } = [];

    /// <summary>Everything declared, for the declared-versus-registered checks.</summary>
    internal IEnumerable<(PluginContributionKind Kind, string Id)> Declared() =>
    [
        .. Commands.Select(x => (PluginContributionKind.Command, x.Id)),
        .. Panes.Select(x => (PluginContributionKind.Pane, x.Id)),
        .. Documents.Select(x => (PluginContributionKind.Document, x.Id)),
        .. OptionsPages.Select(x => (PluginContributionKind.OptionsPage, x.Id)),
        .. HostActions.Select(x => (PluginContributionKind.HostAction, x.Id)),
        .. RequestHooks.Select(x => (PluginContributionKind.RequestHook, x.Id)),
        .. Importers.Select(x => (PluginContributionKind.Importer, x.Id)),
        .. StatusBarItems.Select(x => (PluginContributionKind.StatusBarItem, x.Id)),
        .. RequestMenuItems.Select(x => (PluginContributionKind.RequestMenuItem, x.Id)),
        .. ResponseViewers.Select(x => (PluginContributionKind.ResponseViewer, x.Id)),
        .. McpTools.Select(x => (PluginContributionKind.McpTool, x.Id)),
    ];
}

internal enum PluginContributionKind { Command, Pane, Document, OptionsPage, HostAction, RequestHook, Importer, StatusBarItem, RequestMenuItem, ResponseViewer, McpTool }

/// <summary>One declared contribution. Its id is unique within its kind and is what the plugin registers a handler under.</summary>
public record PluginContribution
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>A FluentIcons symbol name; the shell decides what to do with one it does not know.</summary>
    public string? Icon { get; set; }
}

public sealed record PluginCommandContribution : PluginContribution
{
    /// <summary>The default key gesture, such as <c>Ctrl+Alt+H</c>; the shell parses it.</summary>
    public string? Shortcut { get; set; }
    /// <summary>A command's <see cref="PluginContribution.Title"/> is a menu path, such as <c>Tools/Hello/Say hello</c>; the last segment is its label.</summary>
    [JsonIgnore] public IReadOnlyList<string> TitlePath => Title.Split('/');
}

public sealed record PluginRequestHookContribution : PluginContribution
{
    /// <summary>Also runs on the requests of collection runs and monitors on this computer. Since contract 1.2.</summary>
    public bool Unattended { get; set; }
}

public sealed record PluginImporterContribution : PluginContribution
{
    /// <summary>The file extensions it reads, each with its dot, such as <c>.har</c>.</summary>
    public IReadOnlyList<string> FileExtensions { get; set; } = [];
}

public sealed record PluginStatusBarContribution : PluginContribution
{
    /// <summary>The id of a command in the same manifest, run when the item is clicked.</summary>
    public string? Command { get; set; }
}

public sealed record PluginResponseViewerContribution : PluginContribution
{
    /// <summary>The media types it shows: <c>application/x-foo</c> or a whole family, <c>image/*</c>.</summary>
    public IReadOnlyList<string> ContentTypes { get; set; } = [];

    /// <summary>Whether it shows a response with this Content-Type header, parameters and letter case aside.</summary>
    public bool Matches(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return false;
        var media = contentType.AsSpan();
        if (media.IndexOf(';') is var semicolon and >= 0) media = media[..semicolon];
        media = media.Trim();
        foreach (var type in ContentTypes)
        {
            var match = type.EndsWith("/*", StringComparison.Ordinal)
                ? media.StartsWith(type.AsSpan(0, type.Length - 1), StringComparison.OrdinalIgnoreCase)
                : media.Equals(type, StringComparison.OrdinalIgnoreCase);
            if (match) return true;
        }
        return false;
    }
}

public sealed record PluginMcpToolContribution : PluginContribution
{
    /// <summary>What the tool does and when to use it, for the client choosing among tools.</summary>
    public string Description { get; set; } = "";
    /// <summary>The JSON Schema of its arguments, an object; absent for a tool without any.</summary>
    public JsonElement? InputSchema { get; set; }
}

/// <summary>A problem with one manifest or package field.</summary>
public readonly record struct PluginManifestError(string Field, string Message)
{
    public override string ToString() => $"{Field}: {Message}";
}

/// <summary>A valid manifest, or the reasons there is none.</summary>
public sealed record PluginManifestResult(PluginManifest? Manifest, IReadOnlyList<PluginManifestError> Errors);

/// <summary>The rule for <c>apiVersion</c>: the major matches and the plugin's minor is not above the host's.</summary>
public static class PluginApiCompatibility
{
    public static bool IsCompatible(string pluginApiVersion, string hostApiVersion) =>
        TryParse(pluginApiVersion, out var plugin) && TryParse(hostApiVersion, out var host)
        && plugin.Major == host.Major && plugin.Minor <= host.Minor;

    /// <summary>Why an install refuses this contract version, or null.</summary>
    internal static PluginManifestError? Problem(string pluginApiVersion) => IsCompatible(pluginApiVersion, PostFree.Plugins.PluginApi.Version)
        ? null
        : new("apiVersion", $"The plugin needs contract version {pluginApiVersion}; this app has {PostFree.Plugins.PluginApi.Version}.");

    internal static bool TryParse(string? value, out (int Major, int Minor) version)
    {
        version = default;
        if (value is null) return false;
        var dot = value.IndexOf('.');
        return dot > 0
            && value.AsSpan().IndexOfAnyExcept("0123456789.") < 0
            && int.TryParse(value.AsSpan(0, dot), out version.Major)
            && int.TryParse(value.AsSpan(dot + 1), out version.Minor);
    }
}

internal static partial class PluginManifestValidator
{
    const int MaxShortText = 100, MaxLongText = 2000, MaxIdLength = 128;

    // \z, not $, which also matches before a trailing newline. [0-9], not \d, which also matches other scripts' digits.
    [GeneratedRegex(@"\A[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+\z")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z")]
    private static partial Regex ContributionIdPattern();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*(\+[A-Za-z_][A-Za-z0-9_]*)*\z")]
    private static partial Regex TypeNamePattern();

    [GeneratedRegex(@"\A\.[A-Za-z0-9][A-Za-z0-9._-]*\z")]
    private static partial Regex ExtensionPattern();

    // A type and a subtype or *, so not */*: a viewer offered on every response would be a cost on every response.
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*/([A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*|\*)\z")]
    private static partial Regex ContentTypePattern();

    /// <summary>An id names a folder. Also applied to names read back from the state file and the disk, because those decide what gets deleted and loaded.</summary>
    internal static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= MaxIdLength } && IdPattern().IsMatch(id) && !id.Split('.').Any(PluginPackage.IsReservedDeviceName);

    /// <summary>A version names a folder, so the same goes as for <see cref="IsValidId"/>.</summary>
    internal static bool IsValidVersion(string? version) =>
        version is { Length: > 0 and <= MaxShortText } && VersionPattern().IsMatch(version);

    internal static List<PluginManifestError> Validate(PluginManifest m)
    {
        List<PluginManifestError> errors = [];
        void Add(string field, string message) => errors.Add(new(field, message));

        if (string.IsNullOrWhiteSpace(m.Id)) Add("id", "Required.");
        else if (!IsValidId(m.Id)) Add("id", $"'{m.Id}' is not a reverse-DNS id: use lower-case letters, digits and hyphens in at least two dot-separated parts, such as com.example.hello, at most {MaxIdLength} characters.");

        DisplayText("name", m.Name, MaxShortText, required: true, errors);
        DisplayText("publisher", m.Publisher, MaxShortText, required: true, errors);
        DisplayText("description", m.Description, MaxLongText, required: false, errors);

        if (string.IsNullOrWhiteSpace(m.Version)) Add("version", "Required.");
        else if (!IsValidVersion(m.Version)) Add("version", $"'{m.Version}' is not a version: use major.minor.patch with an optional -prerelease, such as 1.2.0.");

        if (string.IsNullOrWhiteSpace(m.ApiVersion)) Add("apiVersion", "Required.");
        else if (!PluginApiCompatibility.TryParse(m.ApiVersion, out _)) Add("apiVersion", $"'{m.ApiVersion}' is not a version: use major.minor, such as 1.0.");

        if (string.IsNullOrWhiteSpace(m.EntryAssembly)) Add("entryAssembly", "Required.");
        else if (!m.EntryAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || m.EntryAssembly.AsSpan().ContainsAny('/', '\\') || PluginPackage.EntryPathProblem(m.EntryAssembly) is not null)
            Add("entryAssembly", $"'{m.EntryAssembly}' must be a .dll file name at the plugin's root, with no folder.");

        if (string.IsNullOrWhiteSpace(m.EntryType)) Add("entryType", "Required.");
        else if (!TypeNamePattern().IsMatch(m.EntryType)) Add("entryType", $"'{m.EntryType}' is not a full type name, such as Example.HelloPlugin.");

        if (m.Contributions is not { } c)
        {
            Add("contributions", "Must be an object.");
            return errors;
        }
        Contributions("commands", c.Commands, errors, (item, field) =>
        {
            if (item.Title is { Length: > 0 } && item.TitlePath.Any(s => s.Length == 0 || s != s.Trim()))
                Add(field + ".title", $"'{item.Title}' is not a menu path: use non-empty segments separated by '/', such as Tools/Hello/Say hello.");
            if (item.Shortcut is { } shortcut && string.IsNullOrWhiteSpace(shortcut))
                Add(field + ".shortcut", "Leave it out or give a key gesture, such as Ctrl+Alt+H.");
        });
        Contributions("panes", c.Panes, errors);
        Contributions("documents", c.Documents, errors);
        Contributions("optionsPages", c.OptionsPages, errors);
        Contributions("hostActions", c.HostActions, errors);
        Contributions("requestHooks", c.RequestHooks, errors);
        Contributions("importers", c.Importers, errors, (item, field) =>
        {
            if (item.FileExtensions is not { Count: > 0 })
            {
                Add(field + ".fileExtensions", "List at least one file extension, such as .har.");
                return;
            }
            for (var i = 0; i < item.FileExtensions.Count; i++)
                if (item.FileExtensions[i] is null || !ExtensionPattern().IsMatch(item.FileExtensions[i]))
                    Add($"{field}.fileExtensions[{i}]", $"'{item.FileExtensions[i]}' is not a file extension: start it with a dot, such as .har.");
        });
        Contributions("statusBarItems", c.StatusBarItems, errors, (item, field) =>
        {
            if (item.Command is { } command && c.Commands?.Any(x => x?.Id == command) != true)
                Add(field + ".command", $"'{command}' is not the id of a command in this manifest.");
        });
        Contributions("requestMenuItems", c.RequestMenuItems, errors);
        Contributions("responseViewers", c.ResponseViewers, errors, (item, field) =>
        {
            if (item.ContentTypes is not { Count: > 0 })
            {
                Add(field + ".contentTypes", "List at least one media type, such as application/x-foo or image/*.");
                return;
            }
            for (var i = 0; i < item.ContentTypes.Count; i++)
                if (item.ContentTypes[i] is null || !ContentTypePattern().IsMatch(item.ContentTypes[i]))
                    Add($"{field}.contentTypes[{i}]", $"'{item.ContentTypes[i]}' is not a media type: use type/subtype or type/*, such as application/x-foo or image/*.");
        });
        Contributions("mcpTools", c.McpTools, errors, (item, field) =>
        {
            DisplayText(field + ".description", item.Description, MaxLongText, required: true, errors);
            if (item.InputSchema is { } schema && !(schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("object")))
                Add(field + ".inputSchema", "Must be a JSON Schema object with \"type\": \"object\", or left out.");
        });
        if (m.Permissions is null) Add("permissions", "Must be an array.");
        else if (PluginApiCompatibility.TryParse(m.ApiVersion, out var api))
        {
            // A plugin for a newer contract may name a permission this app doesn't know; the version check says so better.
            if (PluginApiCompatibility.IsCompatible(m.ApiVersion, PostFree.Plugins.PluginApi.Version))
                for (var i = 0; i < m.Permissions.Count; i++)
                    if (m.Permissions[i] is not (PluginPermissions.Requests or PluginPermissions.Variables))
                        Add($"permissions[{i}]", $"'{m.Permissions[i]}' is not a permission: use {PluginPermissions.Requests} or {PluginPermissions.Variables}.");
            // An app with contract 1.0 would ignore both and run the plugin without them.
            if (api is { Major: 1, Minor: < 1 } && (m.Permissions.Count > 0 || c.McpTools is { Count: > 0 }))
                Add("apiVersion", "permissions and mcpTools need contract version 1.1.");
            // An older app would ignore it and send those requests without the hook, saying nothing.
            if (api is { Major: 1, Minor: < 2 } && c.RequestHooks?.Any(h => h?.Unattended == true) == true)
                Add("apiVersion", "unattended request hooks need contract version 1.2.");
        }
        return errors;
    }

    static void Contributions<T>(string kind, IReadOnlyList<T>? items, List<PluginManifestError> errors, Action<T, string>? extra = null) where T : PluginContribution
    {
        var kindField = "contributions." + kind;
        if (items is null)
        {
            errors.Add(new(kindField, "Must be an array."));
            return;
        }
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            var field = $"{kindField}[{i}]";
            if (items[i] is not { } item)
            {
                errors.Add(new(field, "Must be an object."));
                continue;
            }
            if (string.IsNullOrWhiteSpace(item.Id)) errors.Add(new(field + ".id", "Required."));
            else if (item.Id.Length > MaxIdLength || !ContributionIdPattern().IsMatch(item.Id)) errors.Add(new(field + ".id", $"'{item.Id}' must start with a letter or digit and use only letters, digits, '.', '_' and '-'."));
            else if (!seen.Add(item.Id)) errors.Add(new(field + ".id", $"'{item.Id}' is declared twice."));
            DisplayText(field + ".title", item.Title, MaxShortText * 2, required: true, errors);
            extra?.Invoke(item, field);
        }
    }

    /// <summary>Text the consent dialog shows. Control and format characters (such as a right-to-left override) could disguise it.</summary>
    static void DisplayText(string field, string? value, int max, bool required, List<PluginManifestError> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required) errors.Add(new(field, "Required."));
            return;
        }
        if (value.Length > max) errors.Add(new(field, $"At most {max} characters."));
        if (value.Any(ch => (char.IsControl(ch) && ch is not ('\n' or '\t')) || char.GetUnicodeCategory(ch) == UnicodeCategory.Format))
            errors.Add(new(field, "Must not contain control or formatting characters."));
    }
}

/// <summary>Compile-time JSON metadata for the manifest and the plugins state file.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, NewLine = "\n", DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PluginManifest))]
[JsonSerializable(typeof(PluginStateFile))]
internal sealed partial class PluginJsonContext : JsonSerializerContext;
