using System.IO.Compression;

namespace PostFree.Core.Tools;

/// <summary>gzip, raw deflate, zlib and brotli over byte arrays (BCL streams), with a cap on decompressed size.</summary>
internal static class Compression
{
    public static readonly string[] Formats = ["gzip", "deflate", "zlib", "brotli"];

    /// <summary>Decompression stops past this many bytes: a small input can expand without bound (zip bomb).</summary>
    public const int MaxOutput = 100 * 1024 * 1024;

    public static CompressionLevel Level(string name) => name switch
    {
        "Fastest" => CompressionLevel.Fastest,
        "Smallest" => CompressionLevel.SmallestSize,
        "None" => CompressionLevel.NoCompression,
        _ => CompressionLevel.Optimal,
    };

    public static byte[] Compress(byte[] data, string format, CompressionLevel level)
    {
        using var output = new MemoryStream();
        using (var z = Wrap(output, format, level)) z.Write(data);
        return output.ToArray();
    }

    /// <summary>
    /// Decompresses <paramref name="data"/> as <paramref name="format"/>, or with "Auto" by its header: gzip (1f 8b), zlib
    /// (78 xx, a valid check), else brotli and then raw deflate (neither has a signature). Returns the format used.
    /// </summary>
    public static (byte[] Data, string Format) Decompress(byte[] data, string format)
    {
        if (format != "Auto") return (Inflate(data, format), format);
        if (data.Length >= 2 && data[0] == 0x1f && data[1] == 0x8b) return (Inflate(data, "gzip"), "gzip");
        if (data.Length >= 2 && (data[0] & 0x0f) == 8 && (data[0] << 8 | data[1]) % 31 == 0) return (Inflate(data, "zlib"), "zlib");
        try { return (Inflate(data, "brotli"), "brotli"); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException)
        {
            try { return (Inflate(data, "deflate"), "deflate"); }
            catch (Exception ex2) when (ex2 is InvalidDataException or InvalidOperationException or IOException)
            {
                throw new InvalidDataException("Not a gzip, zlib, brotli or deflate stream.");
            }
        }
    }

    static byte[] Inflate(byte[] data, string format)
    {
        using var input = new MemoryStream(data, writable: false);
        using var z = Unwrap(input, format);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = z.Read(buffer)) > 0)
        {
            if (output.Length + read > MaxOutput)
                throw new InvalidDataException($"Decompressed output is over {MaxOutput / (1024 * 1024)} MB; stopped (zip bomb guard).");
            output.Write(buffer, 0, read);
        }
        if (output.Length == 0 && data.Length > 0 && format == "brotli") throw new InvalidDataException("Not a brotli stream.");
        return output.ToArray();
    }

    static Stream Wrap(Stream s, string format, CompressionLevel level) => format switch
    {
        "gzip" => new GZipStream(s, level, leaveOpen: true),
        "deflate" => new DeflateStream(s, level, leaveOpen: true),
        "zlib" => new ZLibStream(s, level, leaveOpen: true),
        "brotli" => new BrotliStream(s, level, leaveOpen: true),
        _ => throw new ArgumentException($"Unknown format '{format}'."),
    };

    static Stream Unwrap(Stream s, string format) => format switch
    {
        "gzip" => new GZipStream(s, CompressionMode.Decompress),
        "deflate" => new DeflateStream(s, CompressionMode.Decompress),
        "zlib" => new ZLibStream(s, CompressionMode.Decompress),
        "brotli" => new BrotliStream(s, CompressionMode.Decompress),
        _ => throw new ArgumentException($"Unknown format '{format}'."),
    };
}
