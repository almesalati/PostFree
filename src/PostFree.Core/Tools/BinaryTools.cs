using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace PostFree.Core.Tools;

/// <summary>
/// The "Bytes" family of the Tools window: compression, hex dump, number bases, Unicode inspection, data URIs, file type
/// sniffing, and schema-less protobuf, MessagePack and CBOR decoding. Binary input and output travel as text (base64, hex
/// or UTF-8, picked by an option) so recipes can chain them: base64, then gunzip, then text.
/// </summary>
public static class BinaryTools
{
    const string Category = "Bytes";

    /// <summary>Inputs longer than this many characters are refused (the window runs tools as the user types).</summary>
    const int MaxInput = 10 * 1024 * 1024;

    /// <summary>The hex dump shows at most this many bytes.</summary>
    const int MaxDump = 1024 * 1024;

    /// <summary>The Unicode inspector lists at most this many code points.</summary>
    const int MaxCodePoints = 2000;

    static readonly ToolOption InAny = ToolOption.Choice("in", "Input", "Auto", "Base64", "Hex", "UTF-8");
    static readonly ToolOption InBinary = ToolOption.Choice("in", "Input", "Auto", "Base64", "Hex");

    public static IReadOnlyList<DevTool> All { get; } =
    [
        Tool("bytes-compress", "Compress", "Compress with gzip, raw deflate, zlib or brotli; shows sizes and ratio.",
            [ToolOption.Choice("format", "Format", Compression.Formats), ToolOption.Choice("level", "Level", "Optimal", "Fastest", "Smallest", "None"),
             ToolOption.Choice("in", "Input", "UTF-8", "Base64", "Hex"), ToolOption.Choice("out", "Output", "Base64", "Base64url", "Hex")],
            Compress) with { Keywords = "gzip deflate zlib brotli compress zip", InputHint = "Text or bytes to compress" },

        Tool("bytes-decompress", "Decompress", "Decompress gzip, zlib, brotli or raw deflate, detecting the format from its header.",
            [ToolOption.Choice("format", "Format", ["Auto", .. Compression.Formats]), InBinary, ToolOption.Choice("out", "Output", "UTF-8", "Base64", "Hex")],
            Decompress) with
        {
            Keywords = "gunzip inflate unzip zlib brotli decompress", InputHint = "Paste compressed bytes as base64 or hex",
            Detect = s => s.AsSpan().TrimStart().StartsWith("H4sI", StringComparison.Ordinal),
        },

        Tool("bytes-hexdump", "Hex dump", "Classic hex viewer: offset, hex bytes and ASCII.",
            [InAny, ToolOption.Choice("width", "Bytes per row", "16", "8", "24", "32")], HexDump) with
        { Keywords = "hexdump xxd hex viewer od bytes", InputHint = "Text, base64 or hex" },

        Tool("bytes-base", "Number base converter", "Convert integers between bases 2–64 (big values), with two's complement for negatives.",
            [ToolOption.Choice("from", "From", "Auto", "2", "8", "10", "16", "32", "36", "64", "Custom"),
             ToolOption.Choice("to", "To", "16", "2", "8", "10", "32", "36", "64", "Custom"),
             new ToolOption("radix", "Custom radix", Placeholder: "2–62"),
             ToolOption.Flag("twos", "Two's complement"), ToolOption.Choice("bits", "Bit width", "32", "8", "16", "64")], NumberBase) with
        {
            Keywords = "radix binary octal decimal hexadecimal base36 base convert twos complement",
            InputHint = "A number: 255, 0xff, 0b1010, -42",
            Detect = LooksPrefixedNumber,
        },

        Tool("bytes-unicode", "Unicode inspector", "Code points with names, categories and UTF-8/UTF-16 bytes; normalize; strip invisible characters.",
            [ToolOption.Choice("mode", "Mode", "Inspect", "Strip invisible", "NFC", "NFD", "NFKC", "NFKD")], Unicode) with
        {
            Keywords = "unicode codepoint utf8 utf16 grapheme emoji normalize nfc nfd zero width bidi invisible bom homoglyph",
            InputHint = "Text to inspect",
            Detect = UnicodeInspector.HasInvisible,
        },

        Tool("bytes-data-uri", "Data URI", "Data URI to bytes and MIME type, or bytes to a data URI with the MIME sniffed; image dimensions.",
            [ToolOption.Choice("mode", "Mode", "Auto", "Decode", "Encode"), InAny,
             ToolOption.Choice("out", "Output", "Base64", "Hex", "UTF-8"), new ToolOption("mime", "MIME type", Placeholder: "sniffed")], DataUri) with
        {
            Keywords = "data uri url base64 image inline mime",
            InputHint = "A data: URI, or base64/hex/text to wrap in one",
            Detect = s => s.AsSpan().TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase),
        },

        Tool("bytes-file-type", "File type", "Identify a file type from its magic bytes (about 50 formats).", [InBinary], FileType) with
        {
            Keywords = "magic bytes file type mime signature sniff detect",
            InputHint = "File bytes as base64 or hex",
            Chainable = false,
            Detect = LooksBase64File,
        },

        Tool("bytes-protobuf", "Protobuf decoder", "Decode protobuf wire format without a .proto, like protoc --decode_raw.",
            [InBinary, ToolOption.Choice("out", "Output", "Tree", "JSON"), ToolOption.Flag("grpc", "gRPC framing (5-byte prefix)")], Protobuf) with
        { Keywords = "protobuf proto protocol buffers decode raw grpc wire varint", InputHint = "Protobuf bytes as base64 or hex" },

        Tool("bytes-msgpack", "MessagePack", "MessagePack to JSON, or JSON to MessagePack.",
            [ToolOption.Choice("mode", "Mode", "To JSON", "From JSON"), InBinary, ToolOption.Choice("out", "Output", "Base64", "Hex")], MessagePack) with
        { Keywords = "msgpack messagepack decode encode json binary", InputHint = "MessagePack as base64/hex, or JSON" },

        Tool("bytes-cbor", "CBOR", "CBOR to JSON or diagnostic notation, or JSON to CBOR.",
            [ToolOption.Choice("mode", "Mode", "To JSON", "Diagnostic", "From JSON"), InBinary, ToolOption.Choice("out", "Output", "Base64", "Hex")], Cbor) with
        { Keywords = "cbor rfc8949 rfc7049 diagnostic decode encode json binary cose webauthn", InputHint = "CBOR as base64/hex, or JSON" },
    ];

    static DevTool Tool(string id, string name, string description, ToolOption[] options, Func<string, ToolArgs, ToolResult> run) =>
        DevTool.Sync(id, Category, name, description, options, (input, args) =>
            input.Length > MaxInput ? ToolResult.Fail($"Input is over {MaxInput / (1024 * 1024)} MB.") : run(input, args));

    static KeyValuePair<string, string> F(string key, string value) => new(key, value);

    static string Size(long n) => n.ToString("N0", CultureInfo.InvariantCulture) + (n == 1 ? " byte" : " bytes");

    static string Ratio(long compressed, long original) => original == 0 ? "-"
        : string.Create(CultureInfo.InvariantCulture, $"{100.0 * compressed / original:0.#}% of original ({100.0 - 100.0 * compressed / original:0.#}% saved)");

    // Compression

    static ToolResult Compress(string input, ToolArgs args)
    {
        var data = BinaryText.Parse(input, args.Get("in", "UTF-8"));
        var format = args.Get("format", "gzip");
        var packed = Compression.Compress(data, format, Compression.Level(args.Get("level", "Optimal")));
        return new(BinaryText.Format(packed, args.Get("out", "Base64")),
            [F("Format", format), F("Input size", Size(data.Length)), F("Compressed size", Size(packed.Length)), F("Ratio", Ratio(packed.Length, data.Length))]);
    }

    static ToolResult Decompress(string input, ToolArgs args)
    {
        var data = BinaryText.Parse(input, args.Get("in", "Auto"), binary: true);
        var (plain, format) = Compression.Decompress(data, args.Get("format", "Auto"));
        return new(BinaryText.Format(plain, args.Get("out", "UTF-8")),
            [F("Format", format), F("Compressed size", Size(data.Length)), F("Decompressed size", Size(plain.Length)), F("Ratio", Ratio(data.Length, plain.Length))]);
    }

    // Hex dump

    static ToolResult HexDump(string input, ToolArgs args)
    {
        var data = BinaryText.Parse(input, args.Get("in", "Auto"));
        return new(Dump(data, Math.Clamp(args.Int("width", 16), 1, 64), MaxDump), [F("Size", Size(data.Length))]);
    }

    /// <summary>The classic dump (offset, hex bytes, ASCII) of at most <paramref name="max"/> bytes; also the SQL cell viewer's.</summary>
    internal static string Dump(ReadOnlySpan<byte> data, int width, int max)
    {
        var shown = Math.Min(data.Length, max);
        var sb = new StringBuilder((shown / width + 1) * (10 + width * 4 + 4));
        for (var row = 0; row < shown; row += width)
        {
            sb.Append(row.ToString("x8", CultureInfo.InvariantCulture)).Append("  ");
            for (var i = 0; i < width; i++)
            {
                if (i > 0 && i % 8 == 0) sb.Append(' ');
                if (row + i < shown) sb.Append(HexDigits[data[row + i] >> 4]).Append(HexDigits[data[row + i] & 0xf]).Append(' ');
                else sb.Append("   ");
            }
            sb.Append(" |");
            for (var i = row; i < Math.Min(row + width, shown); i++) sb.Append(data[i] is >= 0x20 and < 0x7f ? (char)data[i] : '.');
            sb.Append("|\n");
        }
        if (shown < data.Length) sb.Append(CultureInfo.InvariantCulture, $"… {Size(data.Length - shown)} more not shown\n");
        sb.Append(shown.ToString("x8", CultureInfo.InvariantCulture)).Append('\n');
        return sb.ToString();
    }

    const string HexDigits = "0123456789abcdef";

    // Number bases

    static readonly (string Label, int Radix)[] AllBases =
        [("Binary", 2), ("Octal", 8), ("Decimal", 10), ("Hex", 16), ("Base 32", 32), ("Base 36", 36), ("Base 64", 64)];

    static ToolResult NumberBase(string input, ToolArgs args)
    {
        var custom = args.Int("radix", 0);
        int Radix(string choice) => choice switch
        {
            "Auto" => 0,
            "Custom" => NumberBases.ValidRadix(custom) ? custom : throw new FormatException("Custom radix must be 2–62 or 64."),
            _ => int.Parse(choice, CultureInfo.InvariantCulture),
        };
        var from = Radix(args.Get("from", "Auto"));
        var to = Radix(args.Get("to", "16"));
        if (to == 0) to = 16;
        var value = NumberBases.Parse(input, from);

        var fields = new List<KeyValuePair<string, string>>();
        Func<int, string> Show = radix => NumberBases.Format(value, radix);
        if (args.Flag("twos"))
        {
            var bits = args.Int("bits", 32);
            var modulus = BigInteger.One << bits;
            var half = modulus >> 1;
            if (value < -half || value >= modulus) throw new OverflowException($"{value} doesn't fit in {bits} bits.");
            var unsigned = value.Sign < 0 ? value + modulus : value;
            var signed = unsigned >= half ? unsigned - modulus : unsigned;
            Show = radix => radix == 10 ? signed.ToString(CultureInfo.InvariantCulture) : NumberBases.Format(unsigned, radix, NumberBases.PadFor(radix, bits));
            fields.Add(F($"Signed ({bits}-bit)", signed.ToString(CultureInfo.InvariantCulture)));
            fields.Add(F($"Unsigned ({bits}-bit)", unsigned.ToString(CultureInfo.InvariantCulture)));
        }
        foreach (var (label, radix) in AllBases) fields.Add(F(label, Show(radix)));
        if (custom > 0 && NumberBases.ValidRadix(custom) && Array.FindIndex(AllBases, b => b.Radix == custom) < 0) fields.Add(F($"Base {custom}", Show(custom)));
        fields.Add(F("Bit length", (value.Sign < 0 ? (-value - 1).GetBitLength() + 1 : value.GetBitLength()).ToString(CultureInfo.InvariantCulture)));
        return new(Show(to), fields);
    }

    static bool LooksPrefixedNumber(string s)
    {
        var t = s.AsSpan().Trim();
        if (t.Length > 0 && t[0] == '-') t = t[1..];
        if (t.Length is < 3 or > 66 || t[0] != '0') return false;
        var digits = char.ToLowerInvariant(t[1]) switch { 'x' => HexDigitsOnly, 'o' => OctalDigits, 'b' => BinaryDigits, _ => null };
        return digits is not null && t[2..].IndexOfAnyExcept(digits) < 0;
    }

    static readonly SearchValues<char> HexDigitsOnly = SearchValues.Create("0123456789abcdefABCDEF_");
    static readonly SearchValues<char> OctalDigits = SearchValues.Create("01234567_");
    static readonly SearchValues<char> BinaryDigits = SearchValues.Create("01_");

    // Unicode

    static ToolResult Unicode(string input, ToolArgs args)
    {
        var mode = args.Get("mode", "Inspect");
        if (mode == "Strip invisible")
        {
            var (text, found) = UnicodeInspector.Strip(input);
            List<KeyValuePair<string, string>> fields = [F("Removed", found.Sum(f => f.Count).ToString(CultureInfo.InvariantCulture))];
            foreach (var (cp, count) in found) fields.Add(F(string.Create(CultureInfo.InvariantCulture, $"U+{cp:X4} {UnicodeInspector.Name(cp)}"), count.ToString(CultureInfo.InvariantCulture)));
            return new(text, fields);
        }
        if (mode != "Inspect")
        {
            var form = mode switch { "NFD" => NormalizationForm.FormD, "NFKC" => NormalizationForm.FormKC, "NFKD" => NormalizationForm.FormKD, _ => NormalizationForm.FormC };
            var normalized = input.Normalize(form);
            return new(normalized, [F("Changed", normalized == input ? "no" : "yes"),
                F("Length", string.Create(CultureInfo.InvariantCulture, $"{input.Length} → {normalized.Length} UTF-16 units"))]);
        }

        var sb = new StringBuilder();
        var cpFields = new List<KeyValuePair<string, string>>();
        int graphemes = 0, codePoints = 0, invisible = 0;
        var e = StringInfo.GetTextElementEnumerator(input);
        while (e.MoveNext())
        {
            graphemes++;
            var element = e.GetTextElement();
            var runes = element.EnumerateRunes().ToList();
            if (codePoints < MaxCodePoints)
                sb.Append(CultureInfo.InvariantCulture, $"{graphemes}. {BinaryJson.Quote(element)}{(runes.Count > 1 ? $"  ({runes.Count} code points)" : "")}\n");
            foreach (var r in runes)
            {
                if (UnicodeInspector.IsInvisible(r.Value)) invisible++;
                if (codePoints++ >= MaxCodePoints) continue;
                var name = UnicodeInspector.Name(r.Value);
                var category = UnicodeInspector.Category(r.Value);
                var u = string.Create(CultureInfo.InvariantCulture, $"U+{r.Value:X4}");
                sb.Append(CultureInfo.InvariantCulture, $"   {u,-8} {UnicodeInspector.Display(r),-3} {name}  {category}  UTF-8 {UnicodeInspector.Utf8Hex(r)}  UTF-16 {UnicodeInspector.Utf16Hex(r)}\n");
                cpFields.Add(F($"{u} {UnicodeInspector.Display(r)}", $"{name} · {category} · UTF-8 {UnicodeInspector.Utf8Hex(r)} · UTF-16 {UnicodeInspector.Utf16Hex(r)}"));
            }
        }
        if (codePoints > MaxCodePoints) sb.Append(CultureInfo.InvariantCulture, $"… {codePoints - MaxCodePoints} more code points not listed\n");
        var inv = CultureInfo.InvariantCulture;
        List<KeyValuePair<string, string>> summary =
        [
            F("Graphemes", graphemes.ToString(inv)), F("Code points", codePoints.ToString(inv)), F("UTF-16 units", input.Length.ToString(inv)),
            F("UTF-8 bytes", Encoding.UTF8.GetByteCount(input).ToString(inv)), F("Invisible", invisible.ToString(inv)),
        ];
        return new(sb.ToString(), [.. summary, .. cpFields]);
    }

    // Data URI and file type

    static ToolResult DataUri(string input, ToolArgs args)
    {
        var trimmed = input.Trim();
        var mode = args.Get("mode", "Auto");
        var decode = mode == "Decode" || mode == "Auto" && trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
        if (!decode)
        {
            var bytes = BinaryText.Parse(input, args.Get("in", "Auto"));
            var kind = FileMagic.Identify(bytes);
            var mime = args.Get("mime", kind?.Mime ?? "application/octet-stream");
            if (mime.StartsWith("text/", StringComparison.Ordinal) && !mime.Contains("charset", StringComparison.OrdinalIgnoreCase)) mime += ";charset=utf-8";
            return new($"data:{mime};base64,{Convert.ToBase64String(bytes)}", Describe(bytes, mime, kind));
        }

        if (!trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) throw new FormatException("A data URI starts with \"data:\".");
        var comma = trimmed.IndexOf(',', StringComparison.Ordinal);
        if (comma < 0) throw new FormatException("A data URI needs a comma before its data.");
        var meta = trimmed[5..comma];
        var isBase64 = meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
        if (isBase64) meta = meta[..^7];
        var declared = meta.Length == 0 ? "text/plain;charset=US-ASCII" : meta;
        var payload = trimmed[(comma + 1)..];
        var data = isBase64 ? BinaryText.Parse(payload.Contains('%', StringComparison.Ordinal) ? Uri.UnescapeDataString(payload) : payload, "Base64") : PercentDecode(payload);
        var fields = Describe(data, declared, FileMagic.Identify(data));
        fields.Insert(1, F("Encoding", isBase64 ? "base64" : "percent-encoded"));
        return new(BinaryText.Format(data, args.Get("out", "Base64")), fields);
    }

    static List<KeyValuePair<string, string>> Describe(byte[] data, string mime, FileKind? kind)
    {
        List<KeyValuePair<string, string>> fields = [F("MIME type", mime), F("Detected", kind is null ? "unknown" : $"{kind.Name} ({kind.Mime})"), F("Size", Size(data.Length))];
        if (FileMagic.ImageSize(data) is var (w, h)) fields.Add(F("Dimensions", string.Create(CultureInfo.InvariantCulture, $"{w} × {h}")));
        return fields;
    }

    /// <summary>Percent-decoding to bytes (a data URI's %XX are bytes, not necessarily UTF-8); other characters as UTF-8.</summary>
    static byte[] PercentDecode(string s)
    {
        var output = new List<byte>(s.Length);
        Span<byte> utf8 = stackalloc byte[4];
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '%' && i + 2 < s.Length && byte.TryParse(s.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                output.Add(b);
                i += 2;
            }
            else if (Rune.DecodeFromUtf16(s.AsSpan(i), out var r, out var used) == OperationStatus.Done)
            {
                output.AddRange(utf8[..r.EncodeToUtf8(utf8)]);
                i += used - 1;
            }
        }
        return [.. output];
    }

    static ToolResult FileType(string input, ToolArgs args)
    {
        var data = BinaryText.Parse(input, args.Get("in", "Auto"), binary: true);
        var kind = FileMagic.Identify(data);
        var fields = new List<KeyValuePair<string, string>>
        {
            F("Type", kind?.Name ?? "unknown"), F("MIME type", kind?.Mime ?? "application/octet-stream"), F("Extension", kind is null ? "-" : "." + kind.Extension),
            F("Size", Size(data.Length)), F("First bytes", Convert.ToHexStringLower(data.AsSpan(0, Math.Min(16, data.Length)))),
        };
        if (FileMagic.ImageSize(data) is var (w, h)) fields.Add(F("Dimensions", string.Create(CultureInfo.InvariantCulture, $"{w} × {h}")));
        return new(kind is null ? "Unknown binary data" : $"{kind.Name} ({kind.Mime}, .{kind.Extension})", fields);
    }

    /// <summary>Base64 whose first characters encode a well-known signature (PNG, JPEG, GIF, PDF, ZIP, RIFF, wasm, ELF, PE).</summary>
    static bool LooksBase64File(string s)
    {
        var t = s.AsSpan().TrimStart();
        foreach (var prefix in Base64Signatures)
            if (t.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    static readonly string[] Base64Signatures = ["iVBORw0KGgo", "/9j/", "R0lGOD", "JVBERi0", "UEsDB", "UklGR", "AGFzbQ", "f0VMR", "TVqQ", "N3q8rycc", "T2dnUw"];

    // Binary decoders

    static ToolResult Protobuf(string input, ToolArgs args)
    {
        var data = BinaryText.Parse(input, args.Get("in", "Auto"), binary: true);
        var json = args.Get("out", "Tree") == "JSON";
        List<byte[]> messages = args.Flag("grpc") ? ProtobufWire.GrpcFrames(data) : [data];
        var sb = new StringBuilder();
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages.Count > 1) sb.Append(CultureInfo.InvariantCulture, $"{(i > 0 ? "\n" : "")}# message {i + 1} ({Size(messages[i].Length)})\n");
            var fields = ProtobufWire.Decode(messages[i]);
            sb.Append(json ? ProtobufWire.ToJson(fields) + "\n" : ProtobufWire.ToTree(fields));
        }
        return new(sb.ToString().TrimEnd('\n'), [F("Size", Size(data.Length)), F("Messages", messages.Count.ToString(CultureInfo.InvariantCulture))]);
    }

    static ToolResult MessagePack(string input, ToolArgs args)
    {
        if (args.Get("mode", "To JSON") == "From JSON")
        {
            var packed = MessagePackCodec.FromJson(input);
            return new(BinaryText.Format(packed, args.Get("out", "Base64")), [F("Size", Size(packed.Length))]);
        }
        var data = BinaryText.Parse(input, args.Get("in", "Auto"), binary: true);
        return new(MessagePackCodec.ToJson(data), [F("Size", Size(data.Length))]);
    }

    static ToolResult Cbor(string input, ToolArgs args)
    {
        var mode = args.Get("mode", "To JSON");
        if (mode == "From JSON")
        {
            var encoded = CborText.FromJson(input);
            return new(BinaryText.Format(encoded, args.Get("out", "Base64")), [F("Size", Size(encoded.Length))]);
        }
        var data = BinaryText.Parse(input, args.Get("in", "Auto"), binary: true);
        return new(mode == "Diagnostic" ? CborText.ToDiagnostic(data) : CborText.ToJson(data), [F("Size", Size(data.Length))]);
    }

    /// <summary>Bytes to and from their text forms: base64 (standard or URL-safe, padding optional), hex (spaces, colons, 0x allowed), UTF-8.</summary>
    static class BinaryText
    {
        static readonly SearchValues<char> HexText = SearchValues.Create("0123456789abcdefABCDEFxX \t\r\n:,");
        static readonly SearchValues<char> Base64Hints = SearchValues.Create("0123456789+/=-_");

        /// <summary>
        /// "Auto" picks hex when the text is only hex digits and separators, then base64 when it decodes and looks like
        /// base64 (no spaces; long, or with digits or + / =), else UTF-8 text, or with <paramref name="binary"/> an error.
        /// </summary>
        public static byte[] Parse(string text, string format, bool binary = false) => format switch
        {
            "Base64" or "Base64url" => FromBase64(text),
            "Hex" => FromHex(text),
            "UTF-8" => Encoding.UTF8.GetBytes(text),
            _ => Auto(text, binary),
        };

        static byte[] Auto(string text, bool binary)
        {
            var t = text.AsSpan().Trim();
            if (t.IsEmpty) return [];
            if (t.IndexOfAnyExcept(HexText) < 0 && TryHex(text) is { } hex) return hex;
            if (t.IndexOfAny(' ', '\t') < 0 && (binary || t.Length >= 12 || t.IndexOfAny(Base64Hints) >= 0))
            {
                try { return FromBase64(text); }
                catch (FormatException) when (!binary) { }
            }
            return binary ? throw new FormatException("Input is neither hex nor base64.") : Encoding.UTF8.GetBytes(text);
        }

        static byte[]? TryHex(string text)
        {
            try { return FromHex(text); }
            catch (FormatException) { return null; }
        }

        static byte[] FromHex(string text)
        {
            var digits = new StringBuilder(text.Length);
            var s = text.AsSpan();
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (c == '0' && i + 1 < s.Length && s[i + 1] is 'x' or 'X' && (i == 0 || !char.IsAsciiHexDigit(s[i - 1]))) { i++; continue; }
                if (char.IsAsciiHexDigit(c)) digits.Append(c);
                else if (!char.IsWhiteSpace(c) && c is not ':' and not ',' and not '-') throw new FormatException($"'{c}' is not a hex digit.");
            }
            if (digits.Length % 2 != 0) throw new FormatException("Hex has an odd number of digits.");
            return Convert.FromHexString(digits.ToString());
        }

        static byte[] FromBase64(string text)
        {
            var sb = new StringBuilder(text.Length + 3);
            foreach (var c in text)
                if (!char.IsWhiteSpace(c) && c != '=') sb.Append(c switch { '-' => '+', '_' => '/', _ => c });
            var pad = sb.Length % 4;
            if (pad == 1) throw new FormatException("Base64 length is invalid.");
            if (pad > 0) sb.Append('=', 4 - pad);
            return Convert.FromBase64String(sb.ToString());
        }

        public static string Format(byte[] data, string format) => format switch
        {
            "Hex" => Convert.ToHexStringLower(data),
            "Base64url" => Base64Url.EncodeToString(data),
            "UTF-8" => System.Text.Unicode.Utf8.IsValid(data) ? Encoding.UTF8.GetString(data)
                : throw new FormatException("The bytes are not valid UTF-8 text; choose Base64 or Hex output."),
            _ => Convert.ToBase64String(data),
        };
    }
}
