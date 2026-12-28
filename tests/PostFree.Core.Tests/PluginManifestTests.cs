using System.Text;
using PostFree.Core.Plugins;
using PostFree.Plugins;

namespace PostFree.Core.Tests;

public sealed class PluginManifestTests
{
    static PluginManifestResult Parse(string json) => PluginManifest.Parse(Encoding.UTF8.GetBytes(json));

    static string Field(string json) => Assert.Single(Parse(json).Errors).Field;

    [Fact]
    public void A_full_manifest_parses()
    {
        var result = Parse(PluginTestKit.Manifest(contributions: PluginTestKit.AllContributions));
        Assert.Empty(result.Errors);
        var m = result.Manifest!;
        Assert.Equal("com.example.test", m.Id);
        Assert.Equal("Used by the tests.", m.Description);
        Assert.Equal(["Tools", "Test", "Say hello"], m.Contributions.Commands[0].TitlePath);
        Assert.Equal("Ctrl+Alt+H", m.Contributions.Commands[0].Shortcut);
        Assert.Equal("Box", m.Contributions.Panes[0].Icon);
        Assert.Equal([".lines"], m.Contributions.Importers[0].FileExtensions);
        Assert.Equal("say", m.Contributions.StatusBarItems[0].Command);
        Assert.Equal("Box", m.Contributions.StatusBarItems[0].Icon);
        Assert.Equal("Test entry", m.Contributions.RequestMenuItems[0].Title);
        Assert.Equal(["application/x-foo", "image/*"], m.Contributions.ResponseViewers[0].ContentTypes);
    }

    [Theory]
    [InlineData("application/x-foo", true)]
    [InlineData("APPLICATION/X-Foo", true)]
    [InlineData("application/x-foo; charset=utf-8", true)]
    [InlineData("  application/x-foo  ;v=1", true)]
    [InlineData("image/png", true)]
    [InlineData("IMAGE/svg+xml", true)]
    [InlineData("image/", true)]
    [InlineData("application/x-foobar", false)]
    [InlineData("application/json", false)]
    [InlineData("imagery/png", false)]
    [InlineData("image", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_viewer_matches_on_the_media_type_alone(string? contentType, bool expected)
    {
        var viewer = new PluginResponseViewerContribution { ContentTypes = ["application/x-foo", "image/*"] };
        Assert.Equal(expected, viewer.Matches(contentType));
    }

    [Fact]
    public void Contributions_are_optional_and_unknown_properties_and_a_bom_are_fine()
    {
        Assert.Empty(Parse(PluginTestKit.Manifest().Replace("\"contributions\": {}", "\"somethingNew\": [1, 2]")).Errors);
        Assert.Empty(Parse("\uFEFF" + PluginTestKit.Manifest()).Errors);
    }

    [Fact]
    public void Every_missing_required_field_is_named()
    {
        var fields = Parse("{}").Errors.Select(e => e.Field);
        Assert.Equal(["apiVersion", "entryAssembly", "entryType", "id", "name", "publisher", "version"], fields.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("Com.Example.Hello")]
    [InlineData("com..hello")]
    [InlineData(".com.hello")]
    [InlineData("com.hello.")]
    [InlineData("com.-hello")]
    [InlineData("com/example.hello")]
    [InlineData("../evil.hello")]
    [InlineData("con.example")]
    [InlineData("com.nul.hello")]
    public void Bad_ids_are_rejected(string id) => Assert.Equal("id", Field(PluginTestKit.Manifest(id: id)));

    [Fact]
    public void An_id_with_a_trailing_newline_is_rejected() => Assert.False(PluginManifestValidator.IsValidId("com.example\n"));

    [Theory]
    [InlineData("1")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("v1.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3/../..")]
    public void Bad_versions_are_rejected(string version) => Assert.Equal("version", Field(PluginTestKit.Manifest(version: version)));

    [Theory]
    [InlineData("1.2.3-beta.1")]
    [InlineData("10.20.30")]
    public void Good_versions_are_accepted(string version) => Assert.Empty(Parse(PluginTestKit.Manifest(version: version)).Errors);

    [Theory]
    [InlineData("1")]
    [InlineData("1.")]
    [InlineData(".1")]
    [InlineData("1.0.0")]
    [InlineData("one.zero")]
    public void Bad_api_versions_are_rejected(string version) => Assert.Equal("apiVersion", Field(PluginTestKit.Manifest(apiVersion: version)));

    [Theory]
    [InlineData("Plugin.exe")]
    [InlineData("sub/Plugin.dll")]
    [InlineData("sub\\\\Plugin.dll")]
    [InlineData("../Plugin.dll")]
    [InlineData("C:/Plugin.dll")]
    public void The_entry_assembly_must_be_a_dll_at_the_root(string name) => Assert.Equal("entryAssembly", Field(PluginTestKit.Manifest(entryAssembly: name)));

    [Theory]
    [InlineData("1Bad")]
    [InlineData("Has Space.Type")]
    [InlineData("A..B")]
    [InlineData("Type, Assembly")]
    public void Bad_entry_types_are_rejected(string type) => Assert.Equal("entryType", Field(PluginTestKit.Manifest(entryType: "X." + type).Replace("X." + type, type)));

    [Fact]
    public void Nested_types_are_accepted() => Assert.Empty(Parse(PluginTestKit.Manifest(entryType: "Example.Outer+Inner")).Errors);

    [Theory]
    [InlineData("""{ "commands": [{ "title": "A/B" }] }""", "contributions.commands[0].id")]
    [InlineData("""{ "commands": [{ "id": "a" }] }""", "contributions.commands[0].title")]
    [InlineData("""{ "commands": [{ "id": "a", "title": "A//B" }] }""", "contributions.commands[0].title")]
    [InlineData("""{ "commands": [{ "id": "a", "title": "/B" }] }""", "contributions.commands[0].title")]
    [InlineData("""{ "commands": [{ "id": "a", "title": "A/B", "shortcut": " " }] }""", "contributions.commands[0].shortcut")]
    [InlineData("""{ "commands": [{ "id": "a b", "title": "A" }] }""", "contributions.commands[0].id")]
    [InlineData("""{ "commands": [{ "id": "a", "title": "A" }, { "id": "a", "title": "B" }] }""", "contributions.commands[1].id")]
    [InlineData("""{ "panes": [{ "id": "a" }] }""", "contributions.panes[0].title")]
    [InlineData("""{ "documents": [{ "title": "A" }] }""", "contributions.documents[0].id")]
    [InlineData("""{ "optionsPages": [{ "title": "A" }] }""", "contributions.optionsPages[0].id")]
    [InlineData("""{ "hostActions": [{ "title": "A" }] }""", "contributions.hostActions[0].id")]
    [InlineData("""{ "requestHooks": [{ "title": "A" }] }""", "contributions.requestHooks[0].id")]
    [InlineData("""{ "importers": [{ "id": "a", "title": "A" }] }""", "contributions.importers[0].fileExtensions")]
    [InlineData("""{ "importers": [{ "id": "a", "title": "A", "fileExtensions": [".ok", "har"] }] }""", "contributions.importers[0].fileExtensions[1]")]
    [InlineData("""{ "statusBarItems": [{ "title": "A" }] }""", "contributions.statusBarItems[0].id")]
    [InlineData("""{ "statusBarItems": [{ "id": "a" }] }""", "contributions.statusBarItems[0].title")]
    [InlineData("""{ "statusBarItems": [{ "id": "a", "title": "A", "command": "nope" }] }""", "contributions.statusBarItems[0].command")]
    [InlineData("""{ "requestMenuItems": [{ "title": "A" }] }""", "contributions.requestMenuItems[0].id")]
    [InlineData("""{ "requestMenuItems": [{ "id": "a", "title": "A" }, { "id": "a", "title": "B" }] }""", "contributions.requestMenuItems[1].id")]
    [InlineData("""{ "responseViewers": [{ "id": "a", "title": "A" }] }""", "contributions.responseViewers[0].contentTypes")]
    [InlineData("""{ "responseViewers": [{ "id": "a", "title": "A", "contentTypes": [] }] }""", "contributions.responseViewers[0].contentTypes")]
    [InlineData("""{ "responseViewers": [{ "id": "a", "title": "A", "contentTypes": ["*/*"] }] }""", "contributions.responseViewers[0].contentTypes[0]")]
    [InlineData("""{ "responseViewers": [{ "id": "a", "title": "A", "contentTypes": ["image/png", "json"] }] }""", "contributions.responseViewers[0].contentTypes[1]")]
    [InlineData("""{ "responseViewers": [{ "id": "a", "title": "A", "contentTypes": ["image/*; q=1"] }] }""", "contributions.responseViewers[0].contentTypes[0]")]
    [InlineData("""{ "responseViewers": [{ "id": "a", "title": "A", "contentTypes": [null] }] }""", "contributions.responseViewers[0].contentTypes[0]")]
    [InlineData("""{ "panes": null }""", "contributions.panes")]
    [InlineData("""{ "panes": [null] }""", "contributions.panes[0]")]
    public void Contribution_errors_name_the_field(string contributions, string field) =>
        Assert.Equal(field, Field(PluginTestKit.Manifest(contributions: contributions)));

    [Fact]
    public void One_id_can_serve_different_kinds() =>
        Assert.Empty(Parse(PluginTestKit.Manifest(contributions: """{ "commands": [{ "id": "a", "title": "A" }], "panes": [{ "id": "a", "title": "A" }] }""")).Errors);

    [Fact]
    public void Text_cannot_be_disguised_with_formatting_characters()
    {
        var json = PluginTestKit.Manifest().Replace("\"Test plugin\"", "\"Trusted\\u202Enigulp\"");
        Assert.Equal("name", Field(json));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{ "contributions": 3 }""")]
    [InlineData("""{ "id": 3 }""")]
    public void Malformed_json_is_an_error_not_an_exception(string json) => Assert.Equal("plugin.json", Field(json));

    [Fact]
    public void The_json_null_document_is_an_error() => Assert.Equal("plugin.json", Field("null"));

    [Theory]
    [InlineData("1.0", "1.0", true)]
    [InlineData("1.0", "1.5", true)]
    [InlineData("1.5", "1.5", true)]
    [InlineData("1.6", "1.5", false)]
    [InlineData("2.0", "1.5", false)]
    [InlineData("1.0", "2.0", false)]
    [InlineData("0.9", "1.0", false)]
    [InlineData("1.10", "1.9", false)]
    [InlineData("1.9", "1.10", true)]
    [InlineData("junk", "1.0", false)]
    public void Api_compatibility_follows_major_and_minor(string plugin, string host, bool expected) =>
        Assert.Equal(expected, PluginApiCompatibility.IsCompatible(plugin, host));

    [Theory]
    [InlineData("1.1", """["requests", "variables"]""", "{}", null)]
    [InlineData("1.1", """["everything"]""", "{}", "permissions[0]")]
    [InlineData("1.1", "null", "{}", "permissions")]
    [InlineData("1.0", """["requests"]""", "{}", "apiVersion")]
    [InlineData("1.0", "[]", """{ "mcpTools": [{ "id": "t", "title": "T", "description": "d" }] }""", "apiVersion")]
    [InlineData("1.0", "[]", "{}", null)]
    [InlineData("1.9", """["from-the-future"]""", "{}", null)] // the version check refuses it, in better words
    [InlineData("1.1", "[]", """{ "mcpTools": [{ "id": "t", "title": "T" }] }""", "contributions.mcpTools[0].description")]
    [InlineData("1.1", "[]", """{ "mcpTools": [{ "id": "t", "title": "T", "description": "d", "inputSchema": { "type": "string" } }] }""", "contributions.mcpTools[0].inputSchema")]
    [InlineData("1.1", "[]", """{ "mcpTools": [{ "id": "t", "title": "T", "description": "d", "inputSchema": { "type": "object" } }] }""", null)]
    [InlineData("1.1", "[]", """{ "requestHooks": [{ "id": "h", "title": "H", "unattended": true }] }""", "apiVersion")]
    [InlineData("1.2", "[]", """{ "requestHooks": [{ "id": "h", "title": "H", "unattended": true }] }""", null)]
    public void Permissions_and_mcp_tools_are_checked(string apiVersion, string permissions, string contributions, string? field)
    {
        var errors = Parse(PluginTestKit.Manifest(apiVersion: apiVersion, permissions: permissions, contributions: contributions)).Errors;
        if (field is null) Assert.Empty(errors);
        else Assert.Equal(field, Assert.Single(errors).Field);
    }

    /// <summary>Editors complete plugin.json from the published schema, so it has to know every property the app reads.</summary>
    [Fact]
    public void The_schema_for_editors_has_every_property()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "PostFree.slnx"))) directory = directory.Parent;
        using var schema = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(directory.FullName, "docs", "site", "plugin.schema.json")));
        var root = schema.RootElement;
        Same(typeof(PluginManifest), root, "$schema");
        var contributions = root.GetProperty("properties").GetProperty("contributions");
        Same(typeof(PluginContributions), contributions);
        foreach (var kind in typeof(PluginContributions).GetProperties())
        {
            var items = contributions.GetProperty("properties").GetProperty(Camel(kind.Name)).GetProperty("items");
            Same(kind.PropertyType.GetGenericArguments()[0], items.TryGetProperty("$ref", out _) ? root.GetProperty("$defs").GetProperty("contribution") : items);
        }

        static string Camel(string name) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name);
        static void Same(Type type, System.Text.Json.JsonElement node, params string[] extra) => Assert.Equal(
            type.GetProperties().Where(p => !p.IsDefined(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false)).Select(p => Camel(p.Name)).Concat(extra).Order(StringComparer.Ordinal),
            node.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_contract_assembly_version_matches_the_api_version()
    {
        var version = typeof(PluginApi).Assembly.GetName().Version!;
        Assert.Equal(PluginApi.Version, $"{version.Major}.{version.Minor}");
    }
}
