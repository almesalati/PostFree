using System.Text;
using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>The grid's type layer: kinds from type names and values, cell text, badges, binary detection, arrays, sorting and typed export.</summary>
public sealed class SqlTypesTests
{
    [Theory]
    [InlineData("jsonb", SqlKind.Json)]
    [InlineData("JSON", SqlKind.Json)]
    [InlineData("bytea", SqlKind.Binary)]
    [InlineData("BLOB", SqlKind.Binary)]
    [InlineData("integer[]", SqlKind.Array)]
    [InlineData("_text", SqlKind.Array)]
    [InlineData("numeric(10,2)", SqlKind.Number)]
    [InlineData("INTEGER", SqlKind.Number)]
    [InlineData("UNSIGNED BIG INT", SqlKind.Number)]
    [InlineData("double precision", SqlKind.Number)]
    [InlineData("timestamp with time zone", SqlKind.TimestampTz)]
    [InlineData("timestamp without time zone", SqlKind.Timestamp)]
    [InlineData("time with time zone", SqlKind.Time)]
    [InlineData("uuid", SqlKind.Uuid)]
    [InlineData("inet", SqlKind.Network)]
    [InlineData("int4range", SqlKind.Range)]
    [InlineData("point", SqlKind.Geometric)]
    [InlineData("boolean", SqlKind.Bool)]
    [InlineData("money", SqlKind.Money)]
    [InlineData("xml", SqlKind.Xml)]
    [InlineData("character varying(20)", SqlKind.Text)]
    [InlineData("", SqlKind.Text)]
    public void Kind_from_the_type_name(string type, SqlKind kind) => Assert.Equal(kind, SqlTypes.KindOf(type));

    [Fact]
    public void Kind_per_value_for_sqlite()
    {
        Assert.Equal(SqlKind.Json, SqlTypes.KindOf("  {\"a\": 1} ", SqlKind.Text));
        Assert.Equal(SqlKind.Text, SqlTypes.KindOf("{not json", SqlKind.Text));
        Assert.Equal(SqlKind.Binary, SqlTypes.KindOf(new byte[] { 1 }, SqlKind.Text));
        Assert.Equal(SqlKind.Number, SqlTypes.KindOf(42L, SqlKind.Text));
        Assert.Equal(SqlKind.Bool, SqlTypes.KindOf(1L, SqlKind.Bool));
    }

    [Fact]
    public void Cells_are_one_readable_line()
    {
        Assert.Equal("{\"a\": 1, \"b\": [1, 2], \"s\": \"x  y\"}", SqlTypes.Display("{\n  \"a\": 1,\n  \"b\": [1, 2],\n  \"s\": \"x  y\"\n}", SqlKind.Json));
        Assert.Equal("JSON", SqlTypes.Badge("{}", SqlKind.Json));
        Assert.Equal("✓ true", SqlTypes.Display("t", SqlKind.Bool));
        Assert.Equal("✗ false", SqlTypes.Display(0L, SqlKind.Bool));
        Assert.Equal("[1, NULL, a b]", SqlTypes.Display("{1,NULL,\"a b\"}", SqlKind.Array));
        Assert.Equal("3", SqlTypes.Badge("{1,NULL,\"a b\"}", SqlKind.Array));
        Assert.Equal("first ⏎…", SqlTypes.Display("first\nsecond", SqlKind.Text));
        Assert.Equal("abc…", SqlTypes.Display("abcdef", SqlKind.Text, max: 3));
        Assert.Equal("123456789012345678901234567890.123456789", SqlTypes.Display("123456789012345678901234567890.123456789", SqlKind.Number)); // exact
        Assert.Equal("", SqlTypes.Display("", SqlKind.Text)); // empty is not NULL
        Assert.Equal("NULL", SqlTypes.Display(null, SqlKind.Text));
        Assert.True(SqlTypes.IsRightAligned(SqlKind.Number));
        Assert.False(SqlTypes.IsRightAligned(SqlKind.Text));
    }

    static readonly byte[] Png = Convert.FromHexString("89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C489");

    [Fact]
    public void Binary_shows_detected_type_and_size_never_raw_bytes()
    {
        Assert.Equal("PNG image · 33 bytes", SqlTypes.Display(Png, SqlKind.Binary));
        var hex = "\\x" + Convert.ToHexString(Png).ToLowerInvariant(); // PostgreSQL's bytea text
        Assert.Equal(Png, SqlTypes.Bytes(hex));
        Assert.Equal("PNG image · 33 bytes", SqlTypes.Display(hex, SqlKind.Binary));
        Assert.True(SqlTypes.IsImage(Png));
        Assert.Equal("png", SqlTypes.Extension(Png));
        Assert.StartsWith("Text · 5 bytes", SqlTypes.Display(Encoding.UTF8.GetBytes("hello"), SqlKind.Binary));
        Assert.Equal("Binary · 3 bytes", SqlTypes.Display(new byte[] { 0, 1, 2 }, SqlKind.Binary));
        var cut = new SqlTruncated(new byte[] { 1, 2, 3, 4 }, 50L * 1024 * 1024);
        Assert.Contains("50.0 MB", SqlTypes.Display(cut, SqlKind.Binary));
        Assert.StartsWith("00000000  89 50 4e 47", SqlTypes.HexDump(Png));
        Assert.Contains("|.PNG........IHDR|", SqlTypes.HexDump(Png));
    }

    [Fact]
    public void Arrays_parse_quotes_nulls_and_nesting()
    {
        Assert.Equal(["1", "2", "3"], SqlTypes.ParseArray("{1,2,3}")!);
        Assert.Equal(["a,b", "say \"hi\"", null, "NULL"], SqlTypes.ParseArray("{\"a,b\",\"say \\\"hi\\\"\",NULL,\"NULL\"}")!);
        Assert.Equal(["{1,2}", "{3,4}"], SqlTypes.ParseArray("{{1,2},{3,4}}")!);
        Assert.Empty(SqlTypes.ParseArray("{}")!);
        Assert.Equal(["5", "6"], SqlTypes.ParseArray("[0:1]={5,6}")!);
        Assert.Null(SqlTypes.ParseArray("not an array"));
    }

    [Fact]
    public void Timestamps_with_zone_get_a_local_time_tooltip()
    {
        Assert.EndsWith("(local time)", SqlTypes.LocalTime("2026-11-03 10:00:00.5+00"));
        Assert.NotNull(SqlTypes.LocalTime("2026-11-03 10:00:00-03:30"));
        Assert.Null(SqlTypes.LocalTime("infinity"));
    }

    [Fact]
    public void Sorting_respects_types()
    {
        object?[] values = ["10", null, "9", "100"];
        Assert.Equal([null, "9", "10", "100"], values.Order(Comparer<object?>.Create((a, b) => SqlTypes.Compare(a, b, SqlKind.Number))));
        Assert.Equal(["10", "100", "9"], new object?[] { "10", "9", "100" }.Order(Comparer<object?>.Create((a, b) => SqlTypes.Compare(a, b, SqlKind.Text))));
        Assert.True(SqlTypes.Compare("f", "t", SqlKind.Bool) < 0);
    }

    [Fact]
    public void Export_keeps_json_nested_numbers_exact_and_binary_as_base64()
    {
        string[] headers = ["doc", "n", "ok", "bin", "tags", "note"];
        SqlKind[] kinds = [SqlKind.Json, SqlKind.Number, SqlKind.Bool, SqlKind.Binary, SqlKind.Array, SqlKind.Text];
        object?[] row = ["{\"a\": [1, 2]}", "12345678901234567890.5", "t", "\\x0102", "{x,NULL,3}", null];
        var json = SqlValues.ToJson(headers, kinds, [row], indented: false);
        Assert.Equal("""[{"doc":{"a":[1,2]},"n":12345678901234567890.5,"ok":true,"bin":"AQI=","tags":["x",null,3],"note":null}]""", json);
        var csv = SqlValues.ToCsv(headers, kinds, [row]);
        Assert.Equal("doc,n,ok,bin,tags,note\r\n\"{\"\"a\"\": [1, 2]}\",12345678901234567890.5,t,AQI=,\"{x,NULL,3}\",\r\n", csv);
        Assert.Equal("doc\tn\n{\"a\": [1, 2]}\t12345678901234567890.5\n", SqlValues.ToTsv(headers, [row], [0, 1]));
        Assert.Equal("{\n  \"a\": [\n    1,\n    2\n  ]\n}", SqlTypes.PrettyJson("{\"a\":[1,2]}"));
        Assert.Null(SqlTypes.PrettyJson("{bad"));
        Assert.True(SqlTypes.IsJsonNumber("-0.5e10"));
        Assert.False(SqlTypes.IsJsonNumber("NaN"));
        Assert.False(SqlTypes.IsJsonNumber("01"));
    }
}
