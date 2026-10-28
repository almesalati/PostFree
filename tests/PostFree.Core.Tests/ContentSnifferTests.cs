using System.Text;
using PostFree.Core.Http;

namespace PostFree.Core.Tests;

public class ContentSnifferTests
{
    static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];
    static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16];
    static readonly byte[] Pdf = "%PDF-1.7\n%âãÏÓ\n"u8.ToArray();

    static BodyKind Detect(string? contentType, string body) => ContentSniffer.Detect(contentType, Encoding.UTF8.GetBytes(body));

    [Theory]
    [InlineData("application/json; charset=utf-8", "{\"a\":1}", BodyKind.Json)]
    [InlineData("application/problem+json", "{}", BodyKind.Json)]
    [InlineData("text/html; charset=UTF-8", "<p>hi</p>", BodyKind.Html)]
    [InlineData("application/xhtml+xml", "<html/>", BodyKind.Html)]
    [InlineData("application/xml", "<a/>", BodyKind.Xml)]
    [InlineData("image/svg+xml", "<svg/>", BodyKind.Svg)]
    [InlineData("text/csv", "a,b", BodyKind.Text)]
    [InlineData("application/javascript", "let a", BodyKind.Text)]
    public void Specific_content_types_are_trusted(string contentType, string body, BodyKind expected) =>
        Assert.Equal(expected, Detect(contentType, body));

    [Theory]
    [InlineData(null, "<!DOCTYPE html><html></html>", BodyKind.Html)]
    [InlineData("application/octet-stream", "  <html lang=en>", BodyKind.Html)]
    [InlineData("text/plain", "<!doctype html>", BodyKind.Html)]
    [InlineData(null, "<?xml version=\"1.0\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\"/>", BodyKind.Svg)]
    [InlineData(null, "<svg viewBox=\"0 0 1 1\"/>", BodyKind.Svg)]
    [InlineData(null, "<?xml version=\"1.0\"?><feed/>", BodyKind.Xml)]
    [InlineData("", "\n [1, 2]", BodyKind.Json)]
    [InlineData("text/plain", "hello", BodyKind.Text)]
    public void Missing_or_generic_types_sniff_the_text(string? contentType, string body, BodyKind expected) =>
        Assert.Equal(expected, Detect(contentType, body));

    [Fact]
    public void Binary_signatures_win_over_the_header()
    {
        Assert.Equal(BodyKind.Pdf, ContentSniffer.Detect("application/octet-stream", Pdf));
        Assert.Equal(BodyKind.Pdf, ContentSniffer.Detect("text/plain", Pdf));
        Assert.Equal(BodyKind.Pdf, ContentSniffer.Detect(null, Pdf));
        Assert.Equal(BodyKind.Image, ContentSniffer.Detect("application/json", Png));
        Assert.Equal(BodyKind.Image, ContentSniffer.Detect(null, Jpeg));
        Assert.Equal(BodyKind.Image, ContentSniffer.Detect(null, "GIF89a\x01\0"u8));
        Assert.Equal(BodyKind.Image, ContentSniffer.Detect(null, "RIFF\0\0\0\0WEBPVP8 "u8));
    }

    [Fact]
    public void Weak_signatures_only_without_a_textual_type()
    {
        byte[] bmp = [(byte)'B', (byte)'M', .. new byte[12], 40, .. new byte[20]];
        Assert.Equal(BodyKind.Image, ContentSniffer.Detect(null, bmp));
        Assert.Equal(BodyKind.Image, ContentSniffer.Detect(null, [0, 0, 1, 0, 1, 0, 16, 16]));
        Assert.Equal(BodyKind.Text, Detect("text/plain", "BMW 3 series, 2019, good condition"));
    }

    [Fact]
    public void Binary_and_empty_bodies()
    {
        Assert.Equal(BodyKind.Empty, ContentSniffer.Detect("application/json", []));
        Assert.Equal(BodyKind.Binary, ContentSniffer.Detect("application/octet-stream", [0x50, 0x4B, 0x03, 0x04, 0, 0, 8, 0]));
        Assert.Equal(BodyKind.Binary, ContentSniffer.Detect("application/zip", [0x50, 0x4B, 0x03, 0x04, 0, 0, 8, 0]));
        Assert.Equal(BodyKind.Image, ContentSniffer.Detect("image/avif", [0, 0, 0, 0x1C, (byte)'f', (byte)'t', (byte)'y', (byte)'p']));
        Assert.Equal(BodyKind.Text, Detect("application/vnd.custom", "plain words"));
    }

    [Fact]
    public void Extensions_follow_the_kind()
    {
        Assert.Equal(".pdf", ContentSniffer.Extension(BodyKind.Pdf, "application/octet-stream", Pdf));
        Assert.Equal(".png", ContentSniffer.Extension(BodyKind.Image, "image/jpeg", Png));
        Assert.Equal(".avif", ContentSniffer.Extension(BodyKind.Image, "image/avif", [0, 0]));
        Assert.Equal(".html", ContentSniffer.Extension(BodyKind.Html, null, []));
    }
}
