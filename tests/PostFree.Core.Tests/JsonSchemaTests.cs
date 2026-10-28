using System.Text.Json;
using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Core.Tests;

/// <summary>Response schemas: validation errors with their JSONPath, inference from a sample, and the schema for a status.</summary>
public sealed class JsonSchemaTests
{
    static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;

    static string[] Errors(string schema, string instance) => [.. JsonSchemaValidator.Validate(J(schema), J(instance)).Select(e => e.ToString())];

    const string User = """
        {
          "type": "object",
          "required": ["id", "email"],
          "additionalProperties": false,
          "properties": {
            "id": {"type": "integer", "minimum": 1},
            "email": {"type": "string", "format": "email"},
            "role": {"enum": ["admin", "user"]},
            "tags": {"type": "array", "items": {"type": "string", "minLength": 1}, "uniqueItems": true, "maxItems": 3},
            "manager": {"$ref": "#"},
            "nickname": {"type": "string", "nullable": true},
            "address": {"$ref": "#/$defs/address"}
          },
          "$defs": {"address": {"type": "object", "properties": {"zip": {"type": "string", "pattern": "^[0-9]{5}$"}}}}
        }
        """;

    [Fact]
    public void A_matching_instance_has_no_errors()
    {
        Assert.Empty(Errors(User, """
            {"id": 1, "email": "a@b.co", "role": "user", "tags": ["x", "y"], "nickname": null,
             "manager": {"id": 2.0, "email": "m@b.co"}, "address": {"zip": "12345"}}
            """));
    }

    [Fact]
    public void Each_violation_is_reported_at_its_path()
    {
        var errors = Errors(User, """
            {"id": 0, "role": "root", "tags": ["x", "", "x", "z"], "extra-key": 1,
             "manager": {"id": "2", "email": "nope"}, "address": {"zip": "1234"}}
            """);
        Assert.Equal(
        [
            "$.email: is required but missing",
            "$.id: must be at least 1, is 0",
            "$.role: must be one of [\"admin\", \"user\"]",
            "$.tags: allows at most 3 items, has 4",
            "$.tags[1]: needs at least 1 characters, has 0",
            "$.tags[2]: repeats item [0] (uniqueItems)",
            "$['extra-key']: is not allowed (additionalProperties is false)",
            "$.manager.id: expected integer, got string",
            "$.manager.email: isn't a valid email",
            "$.address.zip: doesn't match the pattern ^[0-9]{5}$",
        ], errors);
    }

    [Fact]
    public void Combinators_conditionals_and_older_draft_forms()
    {
        Assert.Equal(["$: matches 2 of the oneOf schemas (must match exactly one)"], Errors("""{"oneOf": [{"type": "number"}, {"type": "integer"}]}""", "3"));
        Assert.Equal(["$: matches none of the anyOf schemas"], Errors("""{"anyOf": [{"type": "string"}, {"type": "null"}]}""", "3"));
        Assert.Equal(["$: must not match the \"not\" schema"], Errors("""{"not": {"const": 3}}""", "3"));
        Assert.Equal(["$.zip: is required but missing"],
            Errors("""{"if": {"properties": {"country": {"const": "US"}}}, "then": {"required": ["zip"]}}""", """{"country": "US"}"""));
        Assert.Equal(["$: must be less than 10, is 10"], Errors("""{"maximum": 10, "exclusiveMaximum": true}""", "10")); // draft 4
        Assert.Equal(["$[2]: no more items are allowed"], Errors("""{"items": [{"type": "string"}, {"type": "integer"}], "additionalItems": false}""", """["a", 1, 2]"""));
        Assert.Equal(["$.x: no value is allowed here"], Errors("""{"properties": {"x": false}}""", """{"x": 1}"""));
        Assert.Equal(["$: can't resolve $ref #/components/schemas/Missing"], Errors("""{"$ref": "#/components/schemas/Missing"}""", "1"));
        Assert.Single(Errors("""{"$ref": "#"}""", "1")); // a self-reference stops at the depth limit, once
    }

    [Fact]
    public void Inferred_schema_accepts_the_sample_and_marks_keys_missing_from_some_items_optional()
    {
        var sample = """
            {"users": [{"id": 1, "email": "a@b.co", "joined": "2026-10-28T10:00:00Z"}, {"id": 2.5, "email": "c@d.io"}],
             "next": null, "ok": true}
            """;
        var schema = JsonSchemaInference.Infer(J(sample));

        Assert.Empty(JsonSchemaValidator.Validate(J(schema), J(sample)));
        var items = J(schema).GetProperty("properties").GetProperty("users").GetProperty("items");
        Assert.Equal("""["id","email"]""", items.GetProperty("required").GetRawText().Replace(" ", "", StringComparison.Ordinal).ReplaceLineEndings(""));
        Assert.Equal("number", items.GetProperty("properties").GetProperty("id").GetProperty("type").GetString()); // 1 and 2.5
        Assert.Equal("email", items.GetProperty("properties").GetProperty("email").GetProperty("format").GetString());
        Assert.Equal("date-time", items.GetProperty("properties").GetProperty("joined").GetProperty("format").GetString());
        Assert.Equal("null", J(schema).GetProperty("properties").GetProperty("next").GetProperty("type").GetString());
        Assert.NotEmpty(JsonSchemaValidator.Validate(J(schema), J("""{"users": [{"id": "x", "email": "a@b.co"}], "next": null, "ok": true}""")));
    }

    [Fact]
    public void A_status_uses_its_own_schema_then_its_class_then_default()
    {
        List<ResponseSchema> schemas = [new() { Status = "default" }, new() { Status = "4xx" }, new() { Status = "404" }];
        Assert.Equal("404", ResponseSchema.For(schemas, 404)!.Status);
        Assert.Equal("4xx", ResponseSchema.For(schemas, 400)!.Status);
        Assert.Equal("default", ResponseSchema.For(schemas, 200)!.Status);
        Assert.Null(ResponseSchema.For([new() { Status = "201" }], 200));
    }
}
