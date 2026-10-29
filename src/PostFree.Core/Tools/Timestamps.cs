using System.Globalization;

namespace PostFree.Core.Tools;

/// <param name="IsoUtc">yyyy-MM-ddTHH:mm:ss.fffZ</param>
/// <param name="IsoLocal">The same instant in this machine's time zone, with its offset.</param>
/// <param name="Relative">"3 hours ago", "in 2 days", "just now".</param>
public sealed record TimestampInfo(long UnixSeconds, long UnixMilliseconds, string IsoUtc, string IsoLocal, string Rfc1123, string Relative);

public static class Timestamps
{
    /// <summary>A Unix time (seconds; milliseconds above 10^11), an ISO 8601 or RFC 1123 date, or empty / "now".</summary>
    public static TimestampInfo Parse(string text, DateTimeOffset? now = null)
    {
        var t = text.Trim();
        var at = now ?? DateTimeOffset.UtcNow;
        if (t.Length == 0 || t.Equals("now", StringComparison.OrdinalIgnoreCase)) return From(at, at);
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
        {
            var ms = Math.Abs(n) > 1e11 ? n : n * 1000;
            if (ms is < -62135596800000 or > 253402300799999) throw new FormatException("That Unix time is outside the years 1 to 9999.");
            return From(DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(ms)), at);
        }
        if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)) return From(d, at);
        throw new FormatException("Not a date: enter Unix seconds or milliseconds, an ISO 8601 date (2024-05-01T12:00:00Z) or an RFC 1123 date.");
    }

    public static TimestampInfo From(DateTimeOffset time, DateTimeOffset? now = null)
    {
        var utc = time.ToUniversalTime();
        return new(utc.ToUnixTimeSeconds(), utc.ToUnixTimeMilliseconds(),
            utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            time.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
            utc.ToString("r", CultureInfo.InvariantCulture),
            Relative(utc - (now ?? DateTimeOffset.UtcNow)));
    }

    static string Relative(TimeSpan d)
    {
        var s = Math.Abs(d.TotalSeconds);
        if (s < 45) return "just now";
        var (n, unit) = s switch
        {
            < 3600 => ((long)(s / 60), "minute"),
            < 86400 => ((long)(s / 3600), "hour"),
            < 86400 * 30 => ((long)(s / 86400), "day"),
            < 86400 * 365 => ((long)(s / (86400 * 30.44)), "month"),
            _ => ((long)(s / (86400 * 365.25)), "year"),
        };
        n = Math.Max(n, 1);
        var text = $"{n} {unit}{(n == 1 ? "" : "s")}";
        return d < TimeSpan.Zero ? text + " ago" : "in " + text;
    }
}
