using System.Globalization;

namespace PostFree.Core.Tools;

/// <summary>Day-of-week numbering: Unix cron (0-7, 0 and 7 are Sunday) or Quartz (1-7, 1 is Sunday). Auto picks Quartz for
/// 7-field expressions and ones using <c>?</c>.</summary>
public enum CronDayNumbering { Auto, Unix, Quartz }

/// <summary>
/// A cron expression: 5 fields (minute hour day month weekday), 6 with seconds first, or 7 with a trailing year (Quartz);
/// lists, ranges (wrapping, like FRI-MON), steps, names, <c>?</c>, <c>L</c>, <c>L-n</c>, <c>LW</c>, <c>nW</c>, <c>nL</c>,
/// <c>n#k</c>, and the macros <c>@yearly @monthly @weekly @daily @hourly @reboot</c>. As in Vixie cron, when both day of month
/// and day of week are restricted a day matching either runs.
/// NOTE: a 6-field expression is read as seconds-first (Quartz, Spring), not as minute…weekday plus a year.
/// </summary>
public sealed class CronExpression
{
    static readonly DateTimeFormatInfo Dtf = CultureInfo.InvariantCulture.DateTimeFormat;
    static readonly string[] MonthNames = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];
    static readonly string[] DayNames = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];
    const int FirstYear = 1970, LastYear = 2199;

    public string Source { get; }
    public bool HasSeconds { get; }
    public bool Quartz { get; }
    /// <summary>@reboot: runs at startup, so there are no times to compute.</summary>
    public bool AtStartup { get; }
    /// <summary>The seven fields, normalized: second, minute, hour, day of month, month, day of week, year.</summary>
    public IReadOnlyList<string> Fields => raw;

    readonly string[] raw;
    readonly bool[] sec = new bool[60], min = new bool[60], hour = new bool[24], dom = new bool[32], mon = new bool[13], dow = new bool[7];
    readonly bool[] year = new bool[LastYear - FirstYear + 1];
    readonly bool[] lastDow = new bool[7];
    readonly List<int> nearest = [];
    readonly List<(int Dow, int Nth)> nth = [];
    readonly bool domAny, dowAny, lastWorkday;
    readonly int lastDay = -1;

    CronExpression(string source, string[] fields, bool hasSeconds, bool quartz, bool atStartup)
    {
        (Source, raw, HasSeconds, Quartz, AtStartup) = (source, fields, hasSeconds, quartz, atStartup);
        if (atStartup) return;
        Each(fields[0], e => Range(e, sec, 0, 59, v => v, null, "second"));
        Each(fields[1], e => Range(e, min, 0, 59, v => v, null, "minute"));
        Each(fields[2], e => Range(e, hour, 0, 23, v => v, null, "hour"));
        var lastDayLocal = -1;
        var lastWorkdayLocal = false;
        Each(fields[3], e =>
        {
            if (e == "L") lastDayLocal = 0;
            else if (e.StartsWith("L-", StringComparison.Ordinal)) lastDayLocal = Int(e[2..], 0, 30, "day offset");
            else if (e == "LW") lastWorkdayLocal = true;
            else if (e.Length > 1 && e[^1] == 'W') nearest.Add(Int(e[..^1], 1, 31, "day of month"));
            else Range(e, dom, 1, 31, v => v, null, "day of month");
        });
        (lastDay, lastWorkday) = (lastDayLocal, lastWorkdayLocal);
        Each(fields[4], e => Range(e, mon, 1, 12, v => v, s => Name(s, MonthNames, 1), "month"));
        var (lo, hi) = quartz ? (1, 7) : (0, 7);
        Func<int, int> map = quartz ? v => v - 1 : v => v % 7;
        Func<string, int?> names = s => Name(s, DayNames, quartz ? 1 : 0);
        Each(fields[5], e =>
        {
            if (e == "L") dow[6] = true; // Quartz: L alone is Saturday, the last day of the week
            else if (e.Length > 1 && e[^1] == 'L') lastDow[map(Value(e[..^1], lo, hi, names, "day of week"))] = true;
            else if (e.IndexOf('#') is > 0 and var hash) nth.Add((map(Value(e[..hash], lo, hi, names, "day of week")), Int(e[(hash + 1)..], 1, 5, "week number")));
            else Range(e, dow, lo, hi, map, names, "day of week");
        });
        Each(fields[6], e => Range(e, year, FirstYear, LastYear, v => v - FirstYear, null, "year"));
        domAny = fields[3][0] is '*' or '?';
        dowAny = fields[5][0] is '*' or '?';
    }

    public static CronExpression Parse(string text, CronDayNumbering numbering = CronDayNumbering.Auto)
    {
        text = text.Trim();
        var f = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (f.Length == 1 && text.StartsWith('@'))
        {
            var expanded = text.ToLowerInvariant() switch
            {
                "@yearly" or "@annually" => "0 0 1 1 *",
                "@monthly" => "0 0 1 * *",
                "@weekly" => "0 0 * * 0",
                "@daily" or "@midnight" => "0 0 * * *",
                "@hourly" => "0 * * * *",
                "@reboot" => null,
                _ => throw new FormatException($"Unknown macro {text}: use @yearly, @monthly, @weekly, @daily, @hourly or @reboot"),
            };
            if (expanded is null) return new(text, ["", "", "", "", "", "", ""], false, false, true);
            f = expanded.Split(' ');
        }
        if (f.Length is < 5 or > 7)
            throw new FormatException("A cron expression has 5 fields (minute hour day month weekday), 6 with seconds first, or 7 with a year");
        var quartz = numbering == CronDayNumbering.Quartz || (numbering == CronDayNumbering.Auto && (f.Length == 7 || text.Contains('?', StringComparison.Ordinal)));
        string[] fields = f.Length switch
        {
            5 => ["0", f[0], f[1], f[2], f[3], f[4], "*"],
            6 => [.. f, "*"],
            _ => f,
        };
        for (var i = 0; i < fields.Length; i++) fields[i] = fields[i].ToUpperInvariant();
        return new(text, fields, f.Length > 5, quartz, false);
    }

    static void Each(string field, Action<string> element)
    {
        foreach (var e in field.Split(','))
            element(e.Length > 0 ? e : throw new FormatException($"Empty list item in '{field}'"));
    }

    static int? Name(string s, string[] names, int first) => Array.IndexOf(names, s) is >= 0 and var i ? i + first : null;

    static int Int(string s, int lo, int hi, string what) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= lo && v <= hi ? v : throw new FormatException($"'{s}' is not a valid {what} ({lo}-{hi})");

    static int Value(string s, int lo, int hi, Func<string, int?>? names, string what) =>
        names?.Invoke(s) is { } n ? n : Int(s, lo, hi, what);

    /// <summary>Sets the bits of one list element: <c>*</c>, <c>?</c>, <c>a</c>, <c>a-b</c>, with an optional <c>/step</c>; a range
    /// whose end is below its start wraps (22-2 is 22, 23, 0, 1, 2).</summary>
    static void Range(string e, bool[] bits, int lo, int hi, Func<int, int> map, Func<string, int?>? names, string what)
    {
        var step = 1;
        var slash = e.IndexOf('/');
        if (slash >= 0) step = Int(e[(slash + 1)..], 1, hi - lo + 1, "step");
        var range = slash >= 0 ? e[..slash] : e;
        int a, b;
        if (range is "*" or "?") (a, b) = (lo, hi);
        else if (range.IndexOf('-') is > 0 and var dash) (a, b) = (Value(range[..dash], lo, hi, names, what), Value(range[(dash + 1)..], lo, hi, names, what));
        else
        {
            a = Value(range, lo, hi, names, what);
            b = slash >= 0 ? hi : a;
        }
        var span = hi - lo + 1;
        var count = (b >= a ? b - a : b + span - a) + 1;
        for (var k = 0; k < count; k += step)
        {
            var v = a + k;
            if (v > hi) v -= span;
            bits[map(v)] = true;
        }
    }

    /// <summary>The next run strictly after <paramref name="after"/>, evaluated on <paramref name="zone"/>'s wall clock; null when
    /// there is none before 2200 (e.g. 30 February). A time skipped by a DST jump doesn't run.
    /// NOTE: a wall time repeated when clocks fall back runs once, at its standard-time instant.</summary>
    public DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo zone)
    {
        if (AtStartup) return null;
        var local = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        var t = new DateTime(local.Ticks - local.Ticks % TimeSpan.TicksPerSecond).AddSeconds(1);
        while (t.Year <= LastYear)
        {
            if (t.Year < FirstYear) { t = new DateTime(FirstYear, 1, 1); continue; }
            if (!year[t.Year - FirstYear]) { t = new DateTime(t.Year + 1, 1, 1); continue; }
            if (!mon[t.Month]) { t = new DateTime(t.Year, t.Month, 1).AddMonths(1); continue; }
            if (!DayMatches(t)) { t = t.Date.AddDays(1); continue; }
            if (!hour[t.Hour]) { t = t.Date.AddHours(t.Hour + 1); continue; }
            if (!min[t.Minute]) { t = t.Date.AddHours(t.Hour).AddMinutes(t.Minute + 1); continue; }
            if (!sec[t.Second]) { t = t.AddSeconds(1); continue; }
            if (zone.IsInvalidTime(t)) { t = t.AddSeconds(1); continue; }
            var result = new DateTimeOffset(t, zone.GetUtcOffset(t));
            if (result > after) return result;
            t = t.AddSeconds(1);
        }
        return null;
    }

    /// <summary>Up to <paramref name="count"/> next runs.</summary>
    public List<DateTimeOffset> NextRuns(DateTimeOffset after, TimeZoneInfo zone, int count)
    {
        var list = new List<DateTimeOffset>(count);
        for (var t = after; list.Count < count && Next(t, zone) is { } next; t = next) list.Add(next);
        return list;
    }

    bool DayMatches(DateTime d)
    {
        var days = DateTime.DaysInMonth(d.Year, d.Month);
        var byDom = dom[d.Day]
            || (lastDay >= 0 && d.Day == days - lastDay)
            || (lastWorkday && d.Day == LastWorkday(d.Year, d.Month, days))
            || nearest.Exists(n => d.Day == NearestWorkday(d.Year, d.Month, Math.Min(n, days), days));
        var wd = (int)d.DayOfWeek;
        var byDow = dow[wd] || (lastDow[wd] && d.Day + 7 > days) || nth.Exists(x => x.Dow == wd && (d.Day - 1) / 7 + 1 == x.Nth);
        return domAny || dowAny ? byDom && byDow : byDom || byDow;
    }

    static int LastWorkday(int y, int m, int days) => new DateTime(y, m, days).DayOfWeek switch
    {
        DayOfWeek.Saturday => days - 1,
        DayOfWeek.Sunday => days - 2,
        _ => days,
    };

    /// <summary>Quartz <c>nW</c>: the weekday nearest day n, never crossing into another month.</summary>
    static int NearestWorkday(int y, int m, int n, int days) => new DateTime(y, m, n).DayOfWeek switch
    {
        DayOfWeek.Saturday => n == 1 ? 3 : n - 1,
        DayOfWeek.Sunday => n == days ? n - 2 : n + 1,
        _ => n,
    };

    // ---- Plain English ----

    public string Describe()
    {
        if (AtStartup) return "Once, at system startup (no schedule to compute)";
        var (s, m, h, dm, mo, dw, yr) = (raw[0], raw[1], raw[2], raw[3], raw[4], raw[5], raw[6]);
        var parts = new List<string>();
        if ((!HasSeconds || IsNum(s)) && IsNum(m) && h.Split(',').All(IsNum))
        {
            var times = h.Split(',').Select(x => $"{int.Parse(x, CultureInfo.InvariantCulture):00}:{int.Parse(m, CultureInfo.InvariantCulture):00}"
                + (HasSeconds && s != "0" ? $":{int.Parse(s, CultureInfo.InvariantCulture):00}" : ""));
            parts.Add("At " + And(times));
        }
        else
        {
            if (HasSeconds) parts.Add(Phrase(s, "second", "seconds", "at", null));
            if (m != "*" || !HasSeconds) parts.Add(Phrase(m, "minute", "minutes", "at", null));
            else if (!s.StartsWith('*')) parts.Add("every minute");
            if (h != "*") parts.Add(Phrase(h, "hour", "hours", "at", null));
            else if (IsNum(m)) parts.Add("every hour");
        }

        var days = new List<string>();
        if (dm is not ("*" or "?")) days.Add(dm switch
        {
            "L" => "on the last day of the month",
            "LW" => "on the last weekday of the month",
            _ when dm.StartsWith("L-", StringComparison.Ordinal) => $"{dm[2..]} day(s) before the last day of the month",
            _ when dm.EndsWith('W') && !dm.Contains(',', StringComparison.Ordinal) => $"on the weekday nearest day {dm[..^1]} of the month",
            _ => Phrase(dm, "day", "days", "on", null) + " of the month",
        });
        if (dw is not ("*" or "?")) days.Add(dw switch
        {
            "L" => "on Saturday",
            _ when dw.Length > 1 && dw[^1] == 'L' => $"on the last {DayName(dw[..^1])} of the month",
            _ when dw.IndexOf('#') is > 0 and var i => $"on the {Ordinal(dw[(i + 1)..])} {DayName(dw[..i])} of the month",
            _ => Phrase(dw, "day", "days", "on", DayName),
        });
        if (days.Count > 0) parts.Add(string.Join(" or ", days));
        if (mo != "*") parts.Add(Phrase(mo, "month", "months", "in", x => Dtf.GetMonthName(Value(x, 1, 12, n => Name(n, MonthNames, 1), "month"))));
        if (yr != "*") parts.Add(Phrase(yr, "year", "years", "in", x => x));
        var text = string.Join(", ", parts);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    string DayName(string token)
    {
        var raw = Value(token, Quartz ? 1 : 0, 7, n => Name(n, DayNames, Quartz ? 1 : 0), "day of week");
        return Dtf.GetDayName((DayOfWeek)(Quartz ? raw - 1 : raw % 7));
    }

    static bool IsNum(string s) => s.Length > 0 && s.All(char.IsAsciiDigit);

    static string Ordinal(string n) => n switch { "1" => "first", "2" => "second", "3" => "third", "4" => "fourth", "5" => "fifth", _ => n + "th" };

    static string And(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count <= 1 ? string.Concat(list) : string.Join(", ", list.Take(list.Count - 1)) + " and " + list[^1];
    }

    /// <summary>One field in words: "every 5 minutes", "minutes 0 through 30", "at minutes 0, 15 and 30", "Monday through Friday".</summary>
    static string Phrase(string field, string unit, string units, string prep, Func<string, string>? name)
    {
        var named = name is not null;
        name ??= x => x;
        var items = field.Split(',');
        if (items.Length == 1)
        {
            var e = items[0];
            if (e is "*" or "?") return "every " + unit;
            var slash = e.IndexOf('/');
            if (slash >= 0)
            {
                var (start, step) = (e[..slash], e[(slash + 1)..]);
                var every = step == "1" ? "every " + unit : $"every {step} {units}";
                if (start is "*" or "?") return every;
                if (start.IndexOf('-') is > 0 and var d) return $"{every}, {(named ? "" : units + " ")}{name(start[..d])} through {name(start[(d + 1)..])}";
                return $"{every} starting at {(named ? "" : unit + " ")}{name(start)}";
            }
            if (e.IndexOf('-') is > 0 and var dash) return $"{(named ? "" : units + " ")}{name(e[..dash])} through {name(e[(dash + 1)..])}";
            return $"{prep} {(named ? "" : unit + " ")}{name(e)}";
        }
        return $"{prep} {(named ? "" : units + " ")}" + And(items.Select(e => e.IndexOf('-') is > 0 and var d && !e.Contains('/', StringComparison.Ordinal)
            ? $"{name(e[..d])} through {name(e[(d + 1)..])}" : e.Contains('/', StringComparison.Ordinal) ? e : name(e)));
    }
}
