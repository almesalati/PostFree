using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using PostFree.Core.Tools;

namespace PostFree.Core.Tests;

public sealed class BinaryToolsTests
{
    static async Task<ToolResult> Run(string id, string input, params (string Key, string Value)[] options)
    {
        var tool = BinaryTools.All.Single(t => t.Id == id);
        return await tool.Run(input, new ToolArgs(options.ToDictionary(o => o.Key, o => o.Value)), TestContext.Current.CancellationToken);
    }

    static async Task<ToolResult> Ok(string id, string input, params (string Key, string Value)[] options)
    {
        var result = await Run(id, input, options);
        Assert.Null(result.Error);
        return result;
    }

    static string Field(ToolResult r, string key) => r.Fields!.First(f => f.Key == key).Value;

    static string B64(params byte[] bytes) => Convert.ToBase64String(bytes);

    [Fact]
    public void Ids_are_unique_prefixed_and_in_the_bytes_category()
    {
        Assert.Equal(BinaryTools.All.Count, BinaryTools.All.Select(t => t.Id).Distinct().Count());
        Assert.All(BinaryTools.All, t => { Assert.StartsWith("bytes-", t.Id); Assert.Equal("Bytes", t.Category); });
    }

    [Theory]
    [InlineData("gzip", "gzip")]
    [InlineData("zlib", "zlib")]
    [InlineData("brotli", "brotli")]
    [InlineData("deflate", "deflate")]
    public async Task Compress_round_trips_and_decompress_detects_the_format(string format, string detected)
    {
        var text = string.Concat(Enumerable.Repeat("PostFree compresses text. ", 40));
        var packed = await Ok("bytes-compress", text, ("format", format), ("level", "Smallest"));
        Assert.Equal(format, Field(packed, "Format"));
        Assert.Contains("% saved", Field(packed, "Ratio"), StringComparison.Ordinal);

        var plain = await Ok("bytes-decompress", packed.Output);
        Assert.Equal(text, plain.Output);
        Assert.Equal(detected, Field(plain, "Format"));

        var hex = await Ok("bytes-compress", text, ("format", format), ("out", "Hex"));
        Assert.Equal(text, (await Ok("bytes-decompress", hex.Output, ("format", format), ("in", "Hex"))).Output);
    }

    [Fact]
    public async Task Decompress_detects_base64_gzip_and_stops_at_the_bomb_guard()
    {
        var gzip = BinaryTools.All.Single(t => t.Id == "bytes-decompress");
        Assert.True(gzip.Detect!(Convert.ToBase64String(Compression.Compress("x"u8.ToArray(), "gzip", CompressionLevel.Fastest))));
        Assert.False(gzip.Detect!("hello"));

        var bomb = Compression.Compress(new byte[Compression.MaxOutput + 1], "gzip", CompressionLevel.Fastest);
        var result = await Run("bytes-decompress", Convert.ToBase64String(bomb), ("out", "Base64"));
        Assert.Contains("zip bomb", result.Error, StringComparison.Ordinal);

        Assert.NotNull((await Run("bytes-decompress", "AAECAwQFBgc=")).Error);
    }

    [Fact]
    public async Task Hexdump_shows_offset_hex_and_ascii_columns()
    {
        var r = await Ok("bytes-hexdump", "Hello, World!\n");
        Assert.Equal("00000000  48 65 6c 6c 6f 2c 20 57  6f 72 6c 64 21 0a        |Hello, World!.|\n0000000e\n", r.Output);

        var narrow = await Ok("bytes-hexdump", "00 01 02 41 42 43 44 45 46", ("width", "8"));
        Assert.Equal("00000000  00 01 02 41 42 43 44 45  |...ABCDE|\n00000008  46                       |F|\n00000009\n", narrow.Output);
    }

    [Fact]
    public async Task Base_converts_big_values_negatives_and_twos_complement()
    {
        var r = await Ok("bytes-base", "255");
        Assert.Equal("ff", r.Output);
        Assert.Equal("11111111", Field(r, "Binary"));
        Assert.Equal("377", Field(r, "Octal"));
        Assert.Equal("73", Field(r, "Base 36"));
        Assert.Equal("D/", Field(r, "Base 64"));

        Assert.Equal("10000000000000000", (await Ok("bytes-base", "18446744073709551616")).Output);
        Assert.Equal("1295", (await Ok("bytes-base", "zz", ("from", "36"), ("to", "10"))).Output);
        Assert.Equal("-ff", (await Ok("bytes-base", "-255")).Output);
        Assert.Equal("255", (await Ok("bytes-base", "0b1111_1111", ("to", "10"))).Output);
        Assert.Equal("zz", (await Ok("bytes-base", "1295", ("from", "10"), ("to", "Custom"), ("radix", "36"))).Output);

        var neg = await Ok("bytes-base", "-1", ("twos", "true"), ("bits", "8"));
        Assert.Equal("ff", neg.Output);
        Assert.Equal("11111111", Field(neg, "Binary"));
        Assert.Equal("-1", Field(neg, "Decimal"));
        Assert.Equal("255", Field(neg, "Unsigned (8-bit)"));

        var pattern = await Ok("bytes-base", "0xfffffffe", ("twos", "true"), ("to", "10"));
        Assert.Equal("-2", pattern.Output);
        Assert.NotNull((await Run("bytes-base", "256", ("twos", "true"), ("bits", "8"))).Error);
        Assert.NotNull((await Run("bytes-base", "12g", ("from", "16"))).Error);

        var detect = BinaryTools.All.Single(t => t.Id == "bytes-base").Detect!;
        Assert.True(detect("0xFF"));
        Assert.False(detect("hello"));
    }

    [Fact]
    public async Task Unicode_lists_code_points_of_a_zwj_emoji_and_strips_invisibles()
    {
        var family = "\U0001F468‍\U0001F469‍\U0001F467";
        var r = await Ok("bytes-unicode", family + "é");
        Assert.Equal("2", Field(r, "Graphemes"));
        Assert.Equal("6", Field(r, "Code points"));
        Assert.Equal("2", Field(r, "Invisible"));
        Assert.Contains("U+200D", r.Output, StringComparison.Ordinal);
        Assert.Contains("ZERO WIDTH JOINER", r.Output, StringComparison.Ordinal);
        Assert.Contains("UTF-8 F09F91A8  UTF-16 D83D DC68", r.Output, StringComparison.Ordinal);
        Assert.Contains("LATIN SMALL LETTER E WITH ACUTE", r.Output, StringComparison.Ordinal);
        Assert.Contains("So (OtherSymbol)", r.Output, StringComparison.Ordinal);

        var stripped = await Ok("bytes-unicode", "pay​pal‮.com﻿​", ("mode", "Strip invisible"));
        Assert.Equal("paypal.com", stripped.Output);
        Assert.Equal("4", Field(stripped, "Removed"));
        Assert.Equal("2", Field(stripped, "U+200B ZERO WIDTH SPACE"));
        Assert.Equal("1", Field(stripped, "U+202E RIGHT-TO-LEFT OVERRIDE"));

        Assert.Equal("é", (await Ok("bytes-unicode", "é", ("mode", "NFC"))).Output);
        Assert.Equal("é", (await Ok("bytes-unicode", "é", ("mode", "NFD"))).Output);
        Assert.Equal("fi2", (await Ok("bytes-unicode", "ﬁ²", ("mode", "NFKC"))).Output);

        var detect = BinaryTools.All.Single(t => t.Id == "bytes-unicode").Detect!;
        Assert.True(detect("abc⁦def"));
        Assert.False(detect("plain text é"));
    }

    // Minimal headers: just enough bytes for the type and the dimensions.
    static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 3, 0, 0, 0, 2, 8, 6, 0, 0, 0, 0, 0, 0, 0];
    static readonly byte[] Gif = [.. "GIF89a"u8, 10, 0, 5, 0, 0x80, 0, 0];
    static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, .. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0, 0xFF, 0xC0, 0, 17, 8, 0, 32, 0, 64, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1];
    static readonly byte[] WebP = [.. "RIFF"u8, 22, 0, 0, 0, .. "WEBPVP8X"u8, 10, 0, 0, 0, 0, 0, 0, 0, 99, 0, 0, 49, 0, 0];

    [Theory]
    [InlineData("png", "image/png", "3 × 2")]
    [InlineData("gif", "image/gif", "10 × 5")]
    [InlineData("jpeg", "image/jpeg", "64 × 32")]
    [InlineData("webp", "image/webp", "100 × 50")]
    public async Task Data_uri_sniffs_the_mime_and_reads_image_dimensions(string image, string mime, string size)
    {
        var bytes = image switch { "png" => Png, "gif" => Gif, "jpeg" => Jpeg, _ => WebP };
        var encoded = await Ok("bytes-data-uri", B64(bytes));
        Assert.Equal($"data:{mime};base64,{B64(bytes)}", encoded.Output);
        Assert.Equal(size, Field(encoded, "Dimensions"));

        var decoded = await Ok("bytes-data-uri", encoded.Output);
        Assert.Equal(B64(bytes), decoded.Output);
        Assert.Equal(mime, Field(decoded, "MIME type"));
        Assert.Equal(size, Field(decoded, "Dimensions"));
        Assert.Equal($"{bytes.Length} bytes", Field(decoded, "Size"));
    }

    [Fact]
    public async Task Data_uri_decodes_percent_encoded_text_and_is_detected()
    {
        var r = await Ok("bytes-data-uri", "data:,Hello%2C%20World", ("out", "UTF-8"));
        Assert.Equal("Hello, World", r.Output);
        Assert.Equal("text/plain;charset=US-ASCII", Field(r, "MIME type"));
        Assert.Equal("data:text/plain;charset=utf-8;base64,aGk=", (await Ok("bytes-data-uri", "hi", ("in", "UTF-8"))).Output);
        Assert.True(BinaryTools.All.Single(t => t.Id == "bytes-data-uri").Detect!("data:image/png;base64,iVBOR"));
    }

    [Theory]
    [InlineData("89504e470d0a1a0a0000000d49484452", "PNG image")]
    [InlineData("255044462d312e370a", "PDF document")]
    [InlineData("1f8b0800000000000003", "gzip")]
    [InlineData("0061736d01000000", "WebAssembly module")]
    [InlineData("cafebabe00000034", "Java class")]
    [InlineData("7f454c4602010100", "ELF executable")]
    [InlineData("504b0304140000000800000021000000000000000000000000000b0000005b436f6e74656e745f54797065735d2e786d6c776f72642f", "Word document")]
    [InlineData("524946462400000057415645666d7420", "WAV audio")]
    [InlineData("000000206674797069736f6d", "MPEG-4 (isom)")]
    [InlineData("7b2261223a317d", "JSON")]
    [InlineData("00ff00ff", "unknown")]
    public async Task File_type_identifies_magic_bytes(string hex, string type)
    {
        var r = await Ok("bytes-file-type", hex);
        Assert.Equal(type, Field(r, "Type"));
        Assert.Equal(type, Field(await Ok("bytes-file-type", B64(Convert.FromHexString(hex))), "Type"));
    }

    [Fact]
    public async Task File_type_is_detected_for_base64_signatures()
    {
        var detect = BinaryTools.All.Single(t => t.Id == "bytes-file-type").Detect!;
        Assert.True(detect(B64(Png)));
        Assert.False(detect("hello world"));
        Assert.Equal("3 × 2", Field(await Ok("bytes-file-type", B64(Png)), "Dimensions"));
    }

    // 1: 150, 2: "testing", 3: {1: 150}, 4: packed [1, 2, 3], 5: sint32 -2 (zigzag 3), 6: float 1.0, 7: fixed64 -1.
    const string ProtoHex = "089601" + "120774657374696e67" + "1a03089601" + "2203010203" + "2803" + "350000803f" + "39ffffffffffffffff";

    [Fact]
    public async Task Protobuf_decodes_nested_messages_strings_packed_and_zigzag()
    {
        var r = await Ok("bytes-protobuf", ProtoHex);
        Assert.Equal("""
            1: 150  // varint, sint 75
            2: "testing"
            3 {
              1: 150  // varint, sint 75
            }
            4: <010203>  // 3 bytes, packed varint [1, 2, 3]
            5: 3  // varint, sint -2
            6: 0x3f800000  // fixed32 1065353216, sfixed32 1065353216, float 1
            7: 0xffffffffffffffff  // fixed64 18446744073709551615, sfixed64 -1, double NaN
            """.ReplaceLineEndings("\n"), r.Output);
        Assert.Equal("1", Field(r, "Messages"));

        var json = JsonNode.Parse((await Ok("bytes-protobuf", ProtoHex, ("out", "JSON"))).Output)!;
        Assert.Equal(150, (int)json["1"]!);
        Assert.Equal("testing", (string)json["2"]!);
        Assert.Equal(150, (int)json["3"]!["1"]!);

        var grpc = await Ok("bytes-protobuf", "0000000003089601" + "0000000002" + "1001", ("grpc", "true"));
        Assert.Contains("# message 2", grpc.Output, StringComparison.Ordinal);
        Assert.Contains("2: 1  // varint, sint -1, bool true", grpc.Output, StringComparison.Ordinal);

        Assert.NotNull((await Run("bytes-protobuf", "0896")).Error); // truncated varint
        Assert.NotNull((await Run("bytes-protobuf", "0a05", ("in", "Hex"))).Error); // length past the end
    }

    [Theory]
    [InlineData("""{"compact":true,"schema":0}""", "82a7636f6d70616374c3a6736368656d6100")] // the msgpack.org example
    [InlineData("[1,-1,-33,255,256,65536,-129,4294967296]", "9801ffd0dfccffcd0100ce00010000d1ff7fcf0000000100000000")]
    [InlineData("""["a",null,false,1.5]""", "94a161c0c2cb3ff8000000000000")]
    public async Task MessagePack_round_trips_known_vectors(string json, string hex)
    {
        Assert.Equal(hex, (await Ok("bytes-msgpack", json, ("mode", "From JSON"), ("out", "Hex"))).Output);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse((await Ok("bytes-msgpack", hex)).Output)));
    }

    [Fact]
    public async Task MessagePack_decodes_bin_ext_timestamps_and_non_string_keys()
    {
        Assert.Equal("\"AQID\"", (await Ok("bytes-msgpack", "c403010203")).Output);
        Assert.Equal("\"1970-01-01T00:00:01Z\"", (await Ok("bytes-msgpack", "d6ff00000001")).Output);
        // timestamp 64: 500 ms nanoseconds in the top 30 bits, 1 second below.
        Assert.Equal("\"1970-01-01T00:00:01.5Z\"", (await Ok("bytes-msgpack", "d7ff" + (500_000_000UL << 34 | 1).ToString("x16"))).Output);
        var ext = JsonNode.Parse((await Ok("bytes-msgpack", "d40501")).Output)!;
        Assert.Equal(5, (int)ext["$ext"]!);
        Assert.Equal("AQ==", (string)ext["data"]!);
        Assert.Equal("18446744073709551615", (await Ok("bytes-msgpack", "cfffffffffffffffff")).Output);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"1":2}"""), JsonNode.Parse((await Ok("bytes-msgpack", "810102")).Output)));
        Assert.NotNull((await Run("bytes-msgpack", "c1")).Error);
        Assert.NotNull((await Run("bytes-msgpack", "92 01")).Error);
    }

    [Theory] // RFC 8949 appendix A
    [InlineData("1000000", "1a000f4240")]
    [InlineData("-1", "20")]
    [InlineData("18446744073709551615", "1bffffffffffffffff")]
    [InlineData("18446744073709551616", "c249010000000000000000")]
    [InlineData("-18446744073709551617", "c349010000000000000000")]
    [InlineData("1.5", "f93e00")]
    [InlineData("100000.0", "fa47c35000")]
    [InlineData("1.1", "fb3ff199999999999a")]
    [InlineData("\"IETF\"", "6449455446")]
    [InlineData("[1,[2,3],[4,5]]", "8301820203820405")]
    [InlineData("""{"a":1,"b":[2,3]}""", "a26161016162820203")]
    public async Task Cbor_encodes_rfc_vectors_from_json(string json, string hex) =>
        Assert.Equal(hex, (await Ok("bytes-cbor", json, ("mode", "From JSON"), ("out", "Hex"))).Output);

    [Theory] // RFC 8949 appendix A, decoded
    [InlineData("8301820203820405", "[1, [2, 3], [4, 5]]")]
    [InlineData("9f018202039f0405ffff", "[_ 1, [2, 3], [_ 4, 5]]")]
    [InlineData("a26161016162820203", """{"a": 1, "b": [2, 3]}""")]
    [InlineData("c074323031332d30332d32315432303a30343a30305a", """0("2013-03-21T20:04:00Z")""")]
    [InlineData("4401020304", "h'01020304'")]
    [InlineData("5f42010243030405ff", "(_ h'0102', h'030405')")]
    [InlineData("f93c00", "1.0")]
    [InlineData("f97c00", "Infinity")]
    [InlineData("f7", "undefined")]
    [InlineData("3bffffffffffffffff", "-18446744073709551616")]
    [InlineData("c249010000000000000000", "2(h'010000000000000000')")]
    public async Task Cbor_writes_diagnostic_notation(string hex, string diagnostic) =>
        Assert.Equal(diagnostic, (await Ok("bytes-cbor", hex, ("mode", "Diagnostic"))).Output);

    [Fact]
    public async Task Cbor_to_json_shows_tags_bignums_and_bytes()
    {
        Assert.Equal("\"18446744073709551616\"", (await Ok("bytes-cbor", "c249010000000000000000")).Output);
        var tagged = JsonNode.Parse((await Ok("bytes-cbor", "c074323031332d30332d32315432303a30343a30305a")).Output)!;
        Assert.Equal(0, (int)tagged["tag"]!);
        Assert.Equal("2013-03-21T20:04:00Z", (string)tagged["value"]!);
        Assert.Equal("\"AQIDBA==\"", (await Ok("bytes-cbor", "4401020304")).Output);
        Assert.Equal("-18446744073709551616", (await Ok("bytes-cbor", "3bffffffffffffffff")).Output);
        var json = """{"a":1,"b":[2,3]}""";
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse((await Ok("bytes-cbor", "a26161016162820203")).Output)));
        Assert.NotNull((await Run("bytes-cbor", "8301")).Error);
    }

    [Fact]
    public async Task Input_text_forms_and_the_size_cap()
    {
        Assert.Equal("00000000  ff fe  |..|\n00000002\n", (await Ok("bytes-hexdump", "__4", ("in", "Base64"), ("width", "2"))).Output);
        Assert.Equal("00000000  de ad  |..|\n00000002\n", (await Ok("bytes-hexdump", "0xde, 0xad", ("width", "2"))).Output);
        var big = await Run("bytes-hexdump", new string('a', 10 * 1024 * 1024 + 1));
        Assert.Contains("10 MB", big.Error, StringComparison.Ordinal);
        Assert.Equal("The bytes are not valid UTF-8 text; choose Base64 or Hex output.",
            (await Run("bytes-decompress", B64(Compression.Compress([0xff], "gzip", CompressionLevel.Fastest)))).Error);
    }
}
