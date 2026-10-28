using System.Text;

namespace PostFree.Core.Http;

/// <summary>What a response body is, for picking how to show it.</summary>
public enum BodyKind { Empty, Text, Json, Xml, Html, Svg, Image, Pdf, Binary }

/// <summary>
/// Decides a body's <see cref="BodyKind"/> from its Content-Type and its first bytes. Binary signatures (PDF, PNG, JPEG, GIF, WebP)
/// win over the header, so a PDF sent as <c>application/octet-stream</c> or <c>text/plain</c> is still a PDF. A specific textual type
/// (JSON, XML, HTML, SVG) is trusted; a missing, generic or <c>text/plain</c> type is replaced by what the body looks like.
/// </summary>
public static class ContentSniffer
{
    /// <summary>How much of the body is looked at.</summary>
    const int Window = 1024;

    static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
    static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];
    static ReadOnlySpan<byte> IcoSignature => [0, 0, 1, 0];

    public static BodyKind Detect(string? contentType, ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty) return BodyKind.Empty;
        var ct = MediaType(contentType);
        if (Magic(body, weak: ct.Length == 0 || IsGeneric(ct) || ct.StartsWith("image/", StringComparison.Ordinal)) is { } magic) return magic;

        if (ct.Contains("svg", StringComparison.Ordinal)) return BodyKind.Svg;
        if (ct.StartsWith("image/", StringComparison.Ordinal)) return BodyKind.Image;
        if (ct == "application/pdf") return BodyKind.Pdf;
        if (ct.Contains("html", StringComparison.Ordinal)) return BodyKind.Html;
        if (ct.Contains("json", StringComparison.Ordinal)) return BodyKind.Json;
        if (ct.Contains("xml", StringComparison.Ordinal)) return BodyKind.Xml;
        if (ct.Length > 0 && ct != "text/plain" && !IsGeneric(ct))
            return ct.StartsWith("text/", StringComparison.Ordinal) || IsTextual(ct) || !LooksBinary(body) ? BodyKind.Text : BodyKind.Binary;
        return SniffText(body);
    }

    /// <summary>"application/pdf" from "Application/PDF; charset=…"; empty when missing.</summary>
    static string MediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return "";
        var semi = contentType.IndexOf(';', StringComparison.Ordinal);
        return (semi < 0 ? contentType : contentType[..semi]).Trim().ToLowerInvariant();
    }

    static bool IsGeneric(string ct) => ct is "application/octet-stream" or "binary/octet-stream" or "application/unknown"
        or "application/binary" or "application/x-download" or "application/force-download" or "*/*";

    static bool IsTextual(string ct) => ct.Contains("javascript", StringComparison.Ordinal) || ct.Contains("yaml", StringComparison.Ordinal)
        || ct.Contains("csv", StringComparison.Ordinal) || ct.Contains("graphql", StringComparison.Ordinal)
        || ct == "application/x-www-form-urlencoded";

    /// <summary>
    /// Binary file signatures. <paramref name="weak"/>: also the short ones (BMP "BM", ICO 00 00 01 00) that a text body could start
    /// with by chance, so only when the header doesn't claim a textual type.
    /// </summary>
    static BodyKind? Magic(ReadOnlySpan<byte> b, bool weak)
    {
        if (b.StartsWith("%PDF-"u8)) return BodyKind.Pdf;
        if (b.StartsWith(PngSignature)) return BodyKind.Image;
        if (b.StartsWith(JpegSignature)) return BodyKind.Image;
        if (b.StartsWith("GIF87a"u8) || b.StartsWith("GIF89a"u8)) return BodyKind.Image;
        if (b.Length >= 12 && b.StartsWith("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8)) return BodyKind.Image;
        if (!weak || b.Length < 6) return null;
        if (b.StartsWith("BM"u8) && b.Length >= 26 && b[14] is 12 or 40 or 52 or 56 or 108 or 124) return BodyKind.Image; // DIB header size
        if (b.StartsWith(IcoSignature) && b[4] + b[5] > 0) return BodyKind.Image; // ICO with at least one image
        return null;
    }

    /// <summary>A body with no (or a generic) type: markup, JSON, other text, or binary.</summary>
    static BodyKind SniffText(ReadOnlySpan<byte> body)
    {
        var head = body[..Math.Min(body.Length, Window)];
        if (head.StartsWith("﻿"u8)) head = head[3..]; // UTF-8 BOM
        if (LooksBinary(head)) return BodyKind.Binary;
        var text = Encoding.UTF8.GetString(head).AsSpan().TrimStart();
        if (text.IsEmpty) return BodyKind.Text;
        if (text[0] is '{' or '[') return BodyKind.Json;
        if (text[0] != '<') return BodyKind.Text;
        if (StartsWith(text, "<!doctype html") || StartsWith(text, "<html")) return BodyKind.Html;
        if (StartsWith(text, "<svg")) return BodyKind.Svg;
        if (StartsWith(text, "<?xml") || StartsWith(text, "<!--") || StartsWith(text, "<!doctype"))
        {
            // The root element decides: an XML declaration or comment can come before <svg> or <html>.
            if (text.Contains("<svg", StringComparison.OrdinalIgnoreCase)) return BodyKind.Svg;
            if (text.Contains("<html", StringComparison.OrdinalIgnoreCase)) return BodyKind.Html;
        }
        return text.Contains("<body", StringComparison.OrdinalIgnoreCase) || text.Contains("<head", StringComparison.OrdinalIgnoreCase)
            ? BodyKind.Html : BodyKind.Xml;
    }

    static bool StartsWith(ReadOnlySpan<char> text, string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>NUL bytes, or many control characters other than tab / CR / LF / FF / ESC, in the first bytes.</summary>
    static bool LooksBinary(ReadOnlySpan<byte> body)
    {
        var head = body[..Math.Min(body.Length, Window)];
        var control = 0;
        foreach (var b in head)
        {
            if (b == 0) return true;
            if (b < 0x20 && b is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0C or 0x1B)) control++;
        }
        return control * 10 > head.Length; // over 10 %
    }

    /// <summary>"PDF document", "JSON", … for tooltips and the binary preview.</summary>
    public static string Describe(BodyKind kind) => kind switch
    {
        BodyKind.Empty => "Empty body",
        BodyKind.Json => "JSON",
        BodyKind.Xml => "XML",
        BodyKind.Html => "HTML page",
        BodyKind.Svg => "SVG image",
        BodyKind.Image => "Image",
        BodyKind.Pdf => "PDF document",
        BodyKind.Binary => "Binary data",
        _ => "Text",
    };

    /// <summary>File extension for saving or opening a body of this kind; <paramref name="contentType"/> refines images.</summary>
    public static string Extension(BodyKind kind, string? contentType, ReadOnlySpan<byte> body) => kind switch
    {
        BodyKind.Json => ".json",
        BodyKind.Xml => ".xml",
        BodyKind.Html => ".html",
        BodyKind.Svg => ".svg",
        BodyKind.Pdf => ".pdf",
        BodyKind.Image when body.StartsWith(PngSignature) => ".png",
        BodyKind.Image when body.StartsWith(JpegSignature) => ".jpg",
        BodyKind.Image when body.StartsWith("GIF8"u8) => ".gif",
        BodyKind.Image when body.StartsWith("RIFF"u8) => ".webp",
        BodyKind.Image when body.StartsWith("BM"u8) => ".bmp",
        BodyKind.Image when body.StartsWith(IcoSignature) => ".ico",
        BodyKind.Image => "." + (MediaType(contentType) is ['i', 'm', 'a', 'g', 'e', '/', .. var sub] && sub.All(char.IsAsciiLetterOrDigit) ? sub : "img"),
        BodyKind.Binary => ".bin",
        _ => ".txt",
    };
}
