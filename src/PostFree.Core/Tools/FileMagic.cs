using System.Buffers.Binary;
using System.Text;

namespace PostFree.Core.Tools;

/// <summary>A file format recognized by its leading bytes.</summary>
internal sealed record FileKind(string Name, string Mime, string Extension);

/// <summary>File type from magic bytes (about 45 formats, then a text sniff), and image dimensions from PNG/GIF/JPEG/WebP headers.</summary>
internal static class FileMagic
{
    // (offset, signature hex, name, mime, extension). Order matters only where signatures share a prefix.
    static readonly (int Offset, byte[] Sig, FileKind Kind)[] Table = Build(
    [
        (0, "89504e470d0a1a0a", "PNG image", "image/png", "png"),
        (0, "ffd8ff", "JPEG image", "image/jpeg", "jpg"),
        (0, "474946383761", "GIF image", "image/gif", "gif"),
        (0, "474946383961", "GIF image", "image/gif", "gif"),
        (0, "49492a00", "TIFF image", "image/tiff", "tif"),
        (0, "4d4d002a", "TIFF image", "image/tiff", "tif"),
        (0, "38425053", "Photoshop document", "image/vnd.adobe.photoshop", "psd"),
        (0, "0000000c6a5020200d0a870a", "JPEG 2000 image", "image/jp2", "jp2"),
        (0, "00000100", "ICO icon", "image/x-icon", "ico"),
        (0, "25504446 2d", "PDF document", "application/pdf", "pdf"),
        (0, "25215053", "PostScript", "application/postscript", "ps"),
        (0, "7b5c727466", "RTF document", "application/rtf", "rtf"),
        (0, "d0cf11e0a1b11ae1", "OLE2 compound file (doc, xls, ppt, msi)", "application/x-ole-storage", "doc"),
        (0, "504b0304", "ZIP archive", "application/zip", "zip"),
        (0, "504b0506", "ZIP archive (empty)", "application/zip", "zip"),
        (0, "1f8b", "gzip", "application/gzip", "gz"),
        (0, "425a68", "bzip2", "application/x-bzip2", "bz2"),
        (0, "fd377a585a00", "xz", "application/x-xz", "xz"),
        (0, "377abcaf271c", "7-Zip archive", "application/x-7z-compressed", "7z"),
        (0, "526172211a07", "RAR archive", "application/vnd.rar", "rar"),
        (0, "28b52ffd", "Zstandard", "application/zstd", "zst"),
        (0, "04224d18", "LZ4 frame", "application/x-lz4", "lz4"),
        (0, "4d534346", "Cabinet archive", "application/vnd.ms-cab-compressed", "cab"),
        (257, "7573746172", "tar archive", "application/x-tar", "tar"),
        (0, "0061736d", "WebAssembly module", "application/wasm", "wasm"),
        (0, "7f454c46", "ELF executable", "application/x-elf", "elf"),
        (0, "feedface", "Mach-O executable (32-bit)", "application/x-mach-binary", "macho"),
        (0, "feedfacf", "Mach-O executable (64-bit)", "application/x-mach-binary", "macho"),
        (0, "cefaedfe", "Mach-O executable (32-bit)", "application/x-mach-binary", "macho"),
        (0, "cffaedfe", "Mach-O executable (64-bit)", "application/x-mach-binary", "macho"),
        (0, "4d5a", "Windows executable (PE/DOS)", "application/vnd.microsoft.portable-executable", "exe"),
        (0, "6465780a", "Android DEX", "application/vnd.android.dex", "dex"),
        (0, "53514c69746520666f726d6174203300", "SQLite database", "application/vnd.sqlite3", "sqlite"),
        (0, "50415231", "Parquet", "application/vnd.apache.parquet", "parquet"),
        (0, "4f626a01", "Avro object container", "application/avro", "avro"),
        (0, "4f676753", "Ogg", "audio/ogg", "ogg"),
        (0, "664c6143", "FLAC audio", "audio/flac", "flac"),
        (0, "494433", "MP3 audio (ID3)", "audio/mpeg", "mp3"),
        (0, "fffb", "MP3 audio", "audio/mpeg", "mp3"),
        (0, "fff3", "MP3 audio", "audio/mpeg", "mp3"),
        (0, "4d546864", "MIDI", "audio/midi", "mid"),
        (0, "1a45dfa3", "Matroska / WebM", "video/x-matroska", "mkv"),
        (0, "774f4646", "WOFF font", "font/woff", "woff"),
        (0, "774f4632", "WOFF2 font", "font/woff2", "woff2"),
        (0, "00010000", "TrueType font", "font/ttf", "ttf"),
        (0, "4f54544f", "OpenType font", "font/otf", "otf"),
        (32769, "4344303031", "ISO 9660 disk image", "application/x-iso9660-image", "iso"),
        (0, "2d2d2d2d2d424547494e", "PEM", "application/x-pem-file", "pem"),
        (0, "2321", "Script (shebang)", "text/x-shellscript", "sh"),
    ]);

    static (int, byte[], FileKind)[] Build((int Offset, string Hex, string Name, string Mime, string Ext)[] rows) =>
        [.. rows.Select(r => (r.Offset, Convert.FromHexString(r.Hex.Replace(" ", "", StringComparison.Ordinal)), new FileKind(r.Name, r.Mime, r.Ext)))];

    public static FileKind? Identify(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 12 && b.StartsWith("RIFF"u8))
        {
            var sub = b[8..12];
            if (sub.SequenceEqual("WEBP"u8)) return new("WebP image", "image/webp", "webp");
            if (sub.SequenceEqual("WAVE"u8)) return new("WAV audio", "audio/wav", "wav");
            if (sub.SequenceEqual("AVI "u8)) return new("AVI video", "video/x-msvideo", "avi");
        }
        if (b.Length >= 12 && b[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = Encoding.ASCII.GetString(b[8..12]);
            return brand switch
            {
                "avif" or "avis" => new("AVIF image", "image/avif", "avif"),
                "heic" or "heix" or "mif1" or "msf1" => new("HEIF image", "image/heic", "heic"),
                "qt  " => new("QuickTime video", "video/quicktime", "mov"),
                "M4A " => new("MPEG-4 audio", "audio/mp4", "m4a"),
                _ => new($"MPEG-4 ({brand.Trim()})", "video/mp4", "mp4"),
            };
        }
        if (b.Length >= 8 && b.StartsWith((ReadOnlySpan<byte>)[0xca, 0xfe, 0xba, 0xbe]))
            // Mach-O universal binaries hold a few architectures; a Java class has its major version (45+) there.
            return BinaryPrimitives.ReadUInt32BigEndian(b[4..8]) < 30
                ? new("Mach-O universal binary", "application/x-mach-binary", "macho")
                : new("Java class", "application/java-vm", "class");
        if (b.StartsWith("PK\x03\x04"u8) && OfficeKind(b) is { } office) return office;
        foreach (var (offset, sig, kind) in Table)
            if (b.Length >= offset + sig.Length && b.Slice(offset, sig.Length).SequenceEqual(sig)) return kind;
        return TextKind(b);
    }

    /// <summary>docx/xlsx/pptx/jar/apk/epub are zips; their first entries' names tell them apart.</summary>
    static FileKind? OfficeKind(ReadOnlySpan<byte> b)
    {
        var head = b[..Math.Min(b.Length, 4096)];
        if (head.IndexOf("mimetypeapplication/epub+zip"u8) >= 0) return new("EPUB book", "application/epub+zip", "epub");
        if (head.IndexOf("word/"u8) >= 0) return new("Word document", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "docx");
        if (head.IndexOf("xl/"u8) >= 0) return new("Excel workbook", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "xlsx");
        if (head.IndexOf("ppt/"u8) >= 0) return new("PowerPoint presentation", "application/vnd.openxmlformats-officedocument.presentationml.presentation", "pptx");
        if (head.IndexOf("AndroidManifest.xml"u8) >= 0) return new("Android package", "application/vnd.android.package-archive", "apk");
        if (head.IndexOf("META-INF/MANIFEST.MF"u8) >= 0) return new("Java archive", "application/java-archive", "jar");
        return null;
    }

    /// <summary>No signature: JSON, SVG, HTML, XML, plain UTF-8 text, else null (unknown binary).</summary>
    static FileKind? TextKind(ReadOnlySpan<byte> b)
    {
        var head = b[..Math.Min(b.Length, 1024)];
        if (head.StartsWith((ReadOnlySpan<byte>)[0xef, 0xbb, 0xbf])) head = head[3..];
        if (head.IsEmpty || !LooksText(head, truncated: b.Length > 1024)) return null;
        var text = Encoding.UTF8.GetString(head).TrimStart();
        if (text.StartsWith('{') || text.StartsWith('[')) return new("JSON", "application/json", "json");
        if (text.Contains("<svg", StringComparison.OrdinalIgnoreCase)) return new("SVG image", "image/svg+xml", "svg");
        if (text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            return new("HTML document", "text/html", "html");
        if (text.StartsWith("<?xml", StringComparison.Ordinal)) return new("XML document", "application/xml", "xml");
        return new("Text", "text/plain", "txt");
    }

    static bool LooksText(ReadOnlySpan<byte> b, bool truncated)
    {
        foreach (var c in b)
            if (c < 0x20 && c is not (byte)'\t' and not (byte)'\n' and not (byte)'\r' and not 0x0c) return false;
        // The window may cut a multi-byte sequence at its end; up to 3 trailing bytes are allowed to be incomplete.
        for (var cut = 0; cut <= (truncated ? Math.Min(3, b.Length - 1) : 0); cut++)
            if (System.Text.Unicode.Utf8.IsValid(b[..^cut])) return true;
        return false;
    }

    /// <summary>Width and height from a PNG, GIF, JPEG or WebP header; null for other data or a truncated header.</summary>
    public static (int Width, int Height)? ImageSize(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 24 && b.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47]) && b[12..16].SequenceEqual("IHDR"u8))
            return ((int)BinaryPrimitives.ReadUInt32BigEndian(b[16..]), (int)BinaryPrimitives.ReadUInt32BigEndian(b[20..]));
        if (b.Length >= 10 && b.StartsWith("GIF8"u8))
            return (BinaryPrimitives.ReadUInt16LittleEndian(b[6..]), BinaryPrimitives.ReadUInt16LittleEndian(b[8..]));
        if (b.Length >= 4 && b[0] == 0xff && b[1] == 0xd8) return JpegSize(b);
        if (b.Length >= 30 && b.StartsWith("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8))
        {
            var chunk = b[12..16];
            if (chunk.SequenceEqual("VP8 "u8) && b[23] == 0x9d && b[24] == 0x01 && b[25] == 0x2a)
                return (BinaryPrimitives.ReadUInt16LittleEndian(b[26..]) & 0x3fff, BinaryPrimitives.ReadUInt16LittleEndian(b[28..]) & 0x3fff);
            if (chunk.SequenceEqual("VP8L"u8) && b[20] == 0x2f)
                return (1 + (b[21] | (b[22] & 0x3f) << 8), 1 + (b[22] >> 6 | b[23] << 2 | (b[24] & 0x0f) << 10));
            if (chunk.SequenceEqual("VP8X"u8))
                return (1 + (b[24] | b[25] << 8 | b[26] << 16), 1 + (b[27] | b[28] << 8 | b[29] << 16));
        }
        return null;
    }

    /// <summary>Walks the JPEG segments to the first start-of-frame marker, which holds the height and width.</summary>
    static (int, int)? JpegSize(ReadOnlySpan<byte> b)
    {
        var i = 2;
        while (i + 3 < b.Length)
        {
            if (b[i] != 0xff) return null;
            var marker = b[i + 1];
            if (marker == 0xff) { i++; continue; } // fill byte
            if (marker is 0x01 or (>= 0xd0 and <= 0xd8)) { i += 2; continue; } // standalone markers
            var length = BinaryPrimitives.ReadUInt16BigEndian(b[(i + 2)..]);
            if (marker is >= 0xc0 and <= 0xcf and not 0xc4 and not 0xc8 and not 0xcc)
                return i + 9 <= b.Length ? (BinaryPrimitives.ReadUInt16BigEndian(b[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(b[(i + 5)..])) : null;
            i += 2 + length;
        }
        return null;
    }
}
