using System.Text.Json.Nodes;
using PostFree.Core.Tools;

namespace PostFree.Core.Tests;

public sealed class DataToolsTests
{
    /// <summary>Runs a tool of the Data/Text family with its option defaults plus <paramref name="options"/>.</summary>
    internal static async Task<ToolResult> Run(string id, string input, params (string Key, string Value)[] options)
    {
        var tool = DataTools.All.Single(t => t.Id == id);
        var values = tool.Options.ToDictionary(o => o.Key, o => o.Default);
        foreach (var (key, value) in options) values[key] = value;
        return await tool.Run(input, new ToolArgs(values), TestContext.Current.CancellationToken);
    }

    internal static async Task<string> Output(string id, string input, params (string Key, string Value)[] options)
    {
        var result = await Run(id, input, options);
        Assert.Null(result.Error);
        return result.Output;
    }

    /// <summary>Nested objects, an array of objects with an optional and a nullable field, an array of mixed items and keys
    /// that aren't identifiers.</summary>
    internal const string Sample = """
        {
          "id": 1,
          "first-name": "Ada",
          "address": { "city": "London", "zip": "N1" },
          "items": [
            { "sku": "a", "price": 2, "note": "gift" },
            { "sku": "b", "price": 2.5, "note": null, "tags": ["x"] }
          ],
          "mixed": [1, "two", true],
          "class": "vip"
        }
        """;

    static void AssertSameJson(string expected, string actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)), $"Expected {expected}\nActual {actual}");

    [Fact]
    public void Registry_ids_are_unique_kebab_case_and_prefixed()
    {
        Assert.Equal(DataTools.All.Count, DataTools.All.Select(t => t.Id).Distinct().Count());
        Assert.All(DataTools.All, t =>
        {
            Assert.Matches("^(data|text)-[a-z0-9]+(-[a-z0-9]+)*$", t.Id);
            Assert.Equal(t.Id.StartsWith("data-", StringComparison.Ordinal) ? "Data" : "Text", t.Category);
        });
    }

    [Fact]
    public async Task Format_pretty_prints_minifies_sorts_and_escapes()
    {
        const string json = """{"b":1,"a":{"d":[1,2.50],"c":"é"}}""";
        Assert.Equal("{\n  \"b\": 1,\n  \"a\": {\n    \"d\": [\n      1,\n      2.50\n    ],\n    \"c\": \"é\"\n  }\n}", await Output("data-json-format", json));
        Assert.Equal("""{"a":{"c":"é","d":[1,2.50]},"b":1}""", await Output("data-json-format", json, ("mode", "Minify"), ("sort", "true")));
        Assert.StartsWith("{\n\t\"b\"", await Output("data-json-format", json, ("indent", "Tab")));

        const string text = "say \"hi\"\n\\ok";
        var literal = await Output("data-json-format", text, ("mode", "Escape as string"));
        Assert.Equal("\"say \\\"hi\\\"\\n\\\\ok\"", literal);
        Assert.Equal(text, await Output("data-json-format", literal, ("mode", "Unescape string")));

        var tool = DataTools.All.Single(t => t.Id == "data-json-format");
        Assert.True(tool.Detect!("  \n[1]"));
        Assert.False(tool.Detect!("hello"));
        Assert.NotNull((await Run("data-json-format", "{oops")).Error);
        Assert.Equal("", await Output("data-json-format", "  "));
    }

    [Fact]
    public async Task Yaml_round_trips_and_keeps_order()
    {
        var yaml = await Output("data-json-yaml", Sample);
        Assert.Contains("first-name: Ada", yaml);
        Assert.Contains("class: vip", yaml);
        AssertSameJson(Sample, await Output("data-yaml-json", yaml));

        // strings that would read back as other types stay strings; multi-line text survives
        const string tricky = """{"a":"true","b":"123","c":"","d":"null","e":"x: y","f":"line1\nline2\n","g":{},"h":[],"i":"#hash"}""";
        AssertSameJson(tricky, await Output("data-yaml-json", await Output("data-json-yaml", tricky)));
        Assert.StartsWith("{\n  \"b\": 1,\n  \"a\": 2", await Output("data-yaml-json", "b: 1\na: 2"));
    }

    [Fact]
    public async Task Yaml_stream_with_several_documents_becomes_an_array()
    {
        AssertSameJson("""[{"a":1},{"b":[true,null]},"text"]""", await Output("data-yaml-json", "a: 1\n---\nb:\n  - true\n  - ~\n--- text\n"));
        AssertSameJson("""{"a":1}""", await Output("data-yaml-json", "---\na: 1\n"));
        Assert.StartsWith("Invalid YAML (line 1)", (await Run("data-yaml-json", "a: 'x")).Error);
        Assert.StartsWith("Invalid YAML", (await Run("data-yaml-json", "a: [1, 2\nb: 3")).Error);
    }

    [Fact]
    public async Task Xml_round_trips_attributes_text_and_repeated_elements()
    {
        const string json = """{"order":{"@id":"7","customer":"Ada","line":[{"@sku":"a","#text":"Pen"},{"@sku":"b","#text":"Ink"}],"gift":null,"first name":"x"}}""";
        var xml = await Output("data-json-xml", json);
        Assert.Equal("""
            <order id="7">
              <customer>Ada</customer>
              <line sku="a">Pen</line>
              <line sku="b">Ink</line>
              <gift />
              <first_x0020_name>x</first_x0020_name>
            </order>
            """.ReplaceLineEndings("\n"), xml);
        AssertSameJson(json, await Output("data-xml-json", xml));

        Assert.StartsWith("<data>\n  <item>1</item>", await Output("data-json-xml", "[1,2]", ("root", "data")));
        Assert.NotNull((await Run("data-xml-json", "<!DOCTYPE x [<!ENTITY e 'boom'>]><x>&e;</x>")).Error); // no DTDs
        Assert.True(DataTools.All.Single(t => t.Id == "data-xml-json").Detect!("<?xml version=\"1.0\"?><a/>"));
    }

    [Fact]
    public async Task Csv_round_trips_with_quoting_flattening_and_delimiters()
    {
        const string json = """[{"name":"Ada, Countess","age":36,"address":{"city":"Lon\"don"},"tags":["a","b"],"note":null},{"name":"Bob","age":2.5,"extra":true}]""";
        var csv = await Output("data-json-csv", json);
        Assert.Equal("""
            name,age,address.city,tags,note,extra
            "Ada, Countess",36,"Lon""don","[""a"",""b""]",,
            Bob,2.5,,,,true
            """.ReplaceLineEndings("\n"), csv);
        AssertSameJson("""[{"name":"Ada, Countess","age":36,"address":{"city":"Lon\"don"},"tags":["a","b"],"note":null,"extra":null},{"name":"Bob","age":2.5,"address":{"city":null},"tags":null,"note":null,"extra":true}]""",
            await Output("data-csv-json", csv));

        var tsv = await Output("data-json-csv", """[{"a":"x;y","b":"line\nbreak"}]""", ("delimiter", "Tab"));
        Assert.Equal("a\tb\nx;y\t\"line\nbreak\"", tsv);
        AssertSameJson("""[{"a":"x;y","b":"line\nbreak"}]""", await Output("data-csv-json", "a\tb\r\nx;y\t\"line\nbreak\"\r\n", ("delimiter", "Tab")));
        AssertSameJson("""[["a","007"],["1","2"]]""", await Output("data-csv-json", "a|007\n1|2", ("delimiter", "|"), ("header", "false"), ("infer", "false")));
        AssertSameJson("""[{"a":"007"}]""", await Output("data-csv-json", "a\n\"007\"", ("infer", "false")));
    }

    [Fact]
    public async Task Query_round_trips_flat_and_nested()
    {
        const string json = """{"q":"a b&c","page":"2","user":{"name":"Ada","roles":["admin","dev"]},"tag":["x","y"]}""";
        var query = await Output("data-json-query", json);
        Assert.Equal("q=a%20b%26c&page=2&user[name]=Ada&user[roles][0]=admin&user[roles][1]=dev&tag[0]=x&tag[1]=y", query);
        AssertSameJson(json, await Output("data-query-json", query));
        AssertSameJson(json, await Output("data-query-json", "https://x.test/p?" + query + "#frag"));

        var flat = await Output("data-json-query", """{"tag":["x","y"],"a":1}""", ("brackets", "false"));
        Assert.Equal("tag=x&tag=y&a=1", flat);
        AssertSameJson("""{"tag":["x","y"],"a":"1"}""", await Output("data-query-json", flat, ("brackets", "false")));
        AssertSameJson("""{"a":["1","2"],"b":{"c":"3"}}""", await Output("data-query-json", "a[]=1&a[]=2&b[c]=3"));
        AssertSameJson("""{"a":"1","a[b]":"2"}""", await Output("data-query-json", "a=1&a[b]=2")); // a conflict keeps the key as written
    }

    [Fact]
    public async Task JsonPath_evaluates_with_JsonFilter()
    {
        Assert.Equal("\"Ada\"", await Output("data-jsonpath", Sample, ("path", "$['first-name']")));
        AssertSameJson("""["a","b"]""", await Output("data-jsonpath", Sample, ("path", "items[*].sku")));
        Assert.NotNull((await Run("data-jsonpath", Sample, ("path", "$.items[?"))).Error);
    }

    [Fact]
    public async Task Schema_infers_and_validates()
    {
        var schema = await Output("data-json-schema", Sample);
        Assert.Contains("\"required\"", schema);
        var valid = await Run("data-json-schema", Sample, ("mode", "Validate"), ("schema", schema));
        Assert.Equal("Valid", Assert.Single(valid.Fields!).Value);

        var invalid = await Run("data-json-schema", """{"id":"x","first-name":"Ada","address":{"city":"L","zip":"N"},"items":[],"mixed":[],"class":"v"}""",
            ("mode", "Validate"), ("schema", schema));
        Assert.Null(invalid.Error);
        Assert.Contains(invalid.Fields!, f => f.Key == "$.id");
        Assert.StartsWith("1 error", invalid.Output);
        Assert.NotNull((await Run("data-json-schema", Sample, ("mode", "Validate"))).Error);
    }

    [Fact]
    public async Task Diff_reports_added_removed_and_changed_paths()
    {
        var result = await Run("data-json-diff", """{"a":1,"b":{"c":[1,2]},"gone":true,"odd key":1}""",
            ("other", """{"a":2,"b":{"c":[1,2,3]},"new":"x","odd key":1}"""));
        Assert.Equal([
            new("$.a", "changed: 1 → 2"),
            new("$.b.c[2]", "added: 3"),
            new("$.gone", "removed: true"),
            new("$.new", "added: \"x\""),
        ], result.Fields!);
        Assert.StartsWith("2 added, 1 removed, 1 changed\n~ $.a: 1 → 2\n+ $.b.c[2]: 3", result.Output);
        Assert.Equal("No differences.", await Output("data-json-diff", """{"a":[1,{"b":null}]}""", ("other", """{ "a": [1, {"b": null}] }""")));
        Assert.Contains("second JSON", (await Run("data-json-diff", "{}", ("other", "{"))).Error);
    }

    const string TypeScript = """
        export interface Address {
          city: string;
          zip: string;
        }

        export interface Item {
          sku: string;
          price: number;
          note: string | null;
          tags?: string[];
        }

        export interface Root {
          id: number;
          "first-name": string;
          address: Address;
          items: Item[];
          mixed: unknown[];
          class: string;
        }
        """;

    const string CSharp = """
        using System.Text.Json;
        using System.Text.Json.Serialization;

        // Read with new JsonSerializerOptions(JsonSerializerDefaults.Web): property names match case-insensitively.

        public sealed record Address(
            string City,
            string Zip);

        public sealed record Item(
            string Sku,
            double Price,
            string? Note,
            IReadOnlyList<string>? Tags);

        public sealed record Root(
            int Id,
            [property: JsonPropertyName("first-name")] string FirstName,
            Address Address,
            IReadOnlyList<Item> Items,
            IReadOnlyList<JsonElement> Mixed,
            string Class);
        """;

    const string Go = """
        type Address struct {
        	City string `json:"city"`
        	Zip  string `json:"zip"`
        }

        type Item struct {
        	Sku   string   `json:"sku"`
        	Price float64  `json:"price"`
        	Note  *string  `json:"note"`
        	Tags  []string `json:"tags,omitempty"`
        }

        type Root struct {
        	Id        int64   `json:"id"`
        	FirstName string  `json:"first-name"`
        	Address   Address `json:"address"`
        	Items     []Item  `json:"items"`
        	Mixed     []any   `json:"mixed"`
        	Class     string  `json:"class"`
        }
        """;

    const string Python = """
        from __future__ import annotations

        from dataclasses import dataclass
        from typing import Any


        @dataclass
        class Address:
            city: str
            zip: str


        @dataclass
        class Item:
            sku: str
            price: float
            note: str | None
            tags: list[str] | None = None


        @dataclass
        class Root:
            id: int
            first_name: str  # JSON key "first-name"
            address: Address
            items: list[Item]
            mixed: list[Any]
            class_: str  # JSON key "class"
        """;

    const string TypedDict = """
        from __future__ import annotations

        from typing import Any, NotRequired, TypedDict


        class Address(TypedDict):
            city: str
            zip: str


        class Item(TypedDict):
            sku: str
            price: float
            note: str | None
            tags: NotRequired[list[str]]


        Root = TypedDict("Root", {
            "id": int,
            "first-name": str,
            "address": Address,
            "items": list[Item],
            "mixed": list[Any],
            "class": str,
        })
        """;

    const string Java = """
        import com.fasterxml.jackson.annotation.JsonProperty;
        import java.util.List;

        record Address(
            String city,
            String zip) {}

        record Item(
            String sku,
            double price,
            String note,
            List<String> tags) {}

        public record Root(
            int id,
            @JsonProperty("first-name") String firstName,
            Address address,
            List<Item> items,
            List<Object> mixed,
            @JsonProperty("class") String class_) {}
        """;

    const string Kotlin = """
        import kotlinx.serialization.SerialName
        import kotlinx.serialization.Serializable
        import kotlinx.serialization.json.JsonElement

        @Serializable
        data class Address(
            val city: String,
            val zip: String,
        )

        @Serializable
        data class Item(
            val sku: String,
            val price: Double,
            val note: String?,
            val tags: List<String>? = null,
        )

        @Serializable
        data class Root(
            val id: Int,
            @SerialName("first-name") val firstName: String,
            val address: Address,
            val items: List<Item>,
            val mixed: List<JsonElement>,
            val `class`: String,
        )
        """;

    const string Rust = """
        use serde::{Deserialize, Serialize};

        #[derive(Debug, Clone, Serialize, Deserialize)]
        pub struct Address {
            pub city: String,
            pub zip: String,
        }

        #[derive(Debug, Clone, Serialize, Deserialize)]
        pub struct Item {
            pub sku: String,
            pub price: f64,
            pub note: Option<String>,
            pub tags: Option<Vec<String>>,
        }

        #[derive(Debug, Clone, Serialize, Deserialize)]
        pub struct Root {
            pub id: i64,
            #[serde(rename = "first-name")]
            pub first_name: String,
            pub address: Address,
            pub items: Vec<Item>,
            pub mixed: Vec<serde_json::Value>,
            pub class: String,
        }
        """;

    [Theory]
    [InlineData("TypeScript", "dataclass", TypeScript)]
    [InlineData("C#", "dataclass", CSharp)]
    [InlineData("Go", "dataclass", Go)]
    [InlineData("Python", "dataclass", Python)]
    [InlineData("Python", "TypedDict", TypedDict)]
    [InlineData("Java", "dataclass", Java)]
    [InlineData("Kotlin", "dataclass", Kotlin)]
    [InlineData("Rust", "dataclass", Rust)]
    public async Task Types_snapshot(string lang, string python, string expected) =>
        Assert.Equal(expected.ReplaceLineEndings("\n"), await Output("data-json-types", Sample, ("lang", lang), ("python", python)));

    [Fact]
    public async Task Types_dedupe_shapes_singularize_and_follow_the_options()
    {
        var ts = await Output("data-json-types", """{"billing":{"city":"a"},"shipping":{"city":"b"},"categories":[{"n":1}],"boxes":[{"w":1}],"data":[{"x":1}]}""");
        Assert.Contains("export interface Billing {", ts);
        Assert.Contains("  shipping: Billing;", ts);
        Assert.DoesNotContain("interface Shipping", ts);
        Assert.Contains("  categories: Category[];", ts);
        Assert.Contains("  boxes: Box[];", ts);
        Assert.Contains("  data: DataItem[];", ts);

        // a top-level array: its items are the root type, named by the option
        var cs = await Output("data-json-types", """[{"n":1,"x":null},{"n":3000000000}]""", ("lang", "C#"), ("root", "order line"));
        Assert.Contains("public sealed record OrderLine(\n    long N,\n    JsonElement? X);", cs);
        var plain = await Output("data-json-types", """[{"n":1,"s":"a"},{"n":2,"s":null}]""", ("lang", "Kotlin"), ("optional", "false"), ("ints", "false"));
        Assert.Contains("    val n: Double,\n    val s: String,", plain);

        Assert.Contains("\"$schema\"", await Output("data-json-types", Sample, ("lang", "JSON Schema")));
        Assert.NotNull((await Run("data-json-types", "[1,2]")).Error);
    }

    [Fact]
    public async Task Inputs_over_the_cap_are_refused()
    {
        var big = new string(' ', DataTools.MaxInput) + "1";
        Assert.Contains("MB", (await Run("data-json-format", big)).Error);
        Assert.Contains("MB", (await Run("text-stats", big)).Error);
    }
}
