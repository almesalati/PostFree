using System.Globalization;
using System.Text;

namespace PostFree.Core.Rdp;

/// <summary>
/// The .rdp file of a target, as mstsc writes it: <c>key:type:value</c> lines, CRLF, UTF-16 LE with a BOM (what mstsc, Windows App
/// on macOS and FreeRDP/Remmina all read). Never holds a password. The format has no escaping, so line breaks and other control
/// characters are dropped from values: a host or user name can't add keys of its own.
/// </summary>
public static class RdpFile
{
    public static readonly Encoding Encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);

    public static string Write(RdpSettings s)
    {
        var b = new StringBuilder(1024);
        void S(string key, string? value) => b.Append(key).Append(":s:").Append(Clean(value)).Append("\r\n");
        void I(string key, int value) => b.Append(key).Append(":i:").Append(value.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        void B(string key, bool value) => I(key, value ? 1 : 0);

        S("full address", s.Address);
        if (!string.IsNullOrEmpty(s.User)) S("username", s.User);
        if (!string.IsNullOrEmpty(s.Domain)) S("domain", s.Domain);
        I("screen mode id", s.Display == RdpDisplay.FullScreen ? 2 : 1);
        if (s.Display == RdpDisplay.Fixed)
        {
            I("desktopwidth", s.Width);
            I("desktopheight", s.Height);
            B("smart sizing", true);
        }
        B("dynamic resolution", s.Display != RdpDisplay.Fixed);
        B("use multimon", s.MultiMonitor && s.Display == RdpDisplay.FullScreen);
        I("session bpp", s.ColorDepth);
        B("redirectclipboard", s.Clipboard);
        S("drivestoredirect", s.Drives ? "*" : "");
        B("redirectprinters", s.Printers);
        I("audiomode", (int)s.Audio); // 0 here, 1 on the remote computer, 2 off
        B("enablecredsspsupport", s.Nla);
        I("authentication level", 2); // warn when the server can't be authenticated
        B("administrative session", s.Admin);
        I("connection type", s.ConnectionType);
        B("networkautodetect", s.Performance == RdpPerformance.Auto);
        B("bandwidthautodetect", s.Performance == RdpPerformance.Auto);
        var flags = s.PerformanceFlags;
        B("disable wallpaper", (flags & 0x01) != 0);
        B("disable full window drag", (flags & 0x02) != 0);
        B("disable menu anims", (flags & 0x04) != 0);
        B("disable themes", (flags & 0x08) != 0);
        B("disable cursor setting", (flags & 0x40) != 0);
        B("allow font smoothing", (flags & 0x80) != 0);
        B("allow desktop composition", (flags & 0x100) != 0);
        if (s.Gateway != RdpGateway.None && !string.IsNullOrWhiteSpace(s.GatewayHost))
        {
            S("gatewayhostname", s.GatewayHost);
            I("gatewayusagemethod", s.Gateway == RdpGateway.Always ? 1 : 2);
            I("gatewayprofileusagemethod", 1); // use these settings, not the client's defaults
            I("gatewaycredentialssource", 4); // ask (or reuse the session's)
        }
        else I("gatewayusagemethod", 4); // don't use one (and bypass for local addresses)
        B("prompt for credentials", false);
        return b.ToString();
    }

    /// <summary>The value without line breaks or other control characters (the format can't carry them).</summary>
    public static string Clean(string? value) =>
        string.IsNullOrEmpty(value) || !value.Any(char.IsControl) ? value ?? "" : string.Concat(value.Where(c => !char.IsControl(c)));

    /// <summary>
    /// Writes the target's .rdp file into <paramref name="folder"/> (<c>.postfree/temp/rdp</c>) for an external client to open, after
    /// removing files left there by earlier launches. The client reads it shortly after it starts.
    /// </summary>
    // NOTE: a launched client reads the file some time after the launch returns, so it is removed on the next launch once it is
    // older than ten minutes rather than right away; a launch-and-wait handshake per client would allow deleting it sooner.
    public static string WriteTemp(RdpSettings s, string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateFiles(folder, "*.rdp"))
            try
            {
                if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddMinutes(-10)) File.Delete(old);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var name = string.Concat(s.Host.Take(40).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_'));
        var path = Path.Combine(folder, $"{name}-{Guid.NewGuid():N}.rdp");
        File.WriteAllText(path, Write(s), Encoding);
        return path;
    }
}
