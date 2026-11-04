using System.Globalization;

namespace PostFree.Core.ServerOps;

/// <summary>A mounted filesystem (<c>df -PTk</c>).</summary>
public sealed record DiskUsage(string Filesystem, string Type, long SizeKb, long UsedKb, long AvailableKb, int UsePercent, string Mount);

/// <summary>A network interface and its addresses (<c>ip -o addr</c>).</summary>
public sealed record NetInterface(string Name, IReadOnlyList<string> Addresses);

/// <summary>What a Linux host is: read once when the server tab opens (and on Refresh) with <see cref="LinuxStats.FactsCommand"/>.</summary>
public sealed record LinuxFacts
{
    /// <summary>uname -s: "Linux" here; anything else is a host these tabs don't manage.</summary>
    public string Kernel { get; init; } = "";
    public string KernelRelease { get; init; } = "";
    public string Machine { get; init; } = "";
    /// <summary>PRETTY_NAME of /etc/os-release ("Ubuntu 24.04.1 LTS").</summary>
    public string OsName { get; init; } = "";
    public string HostName { get; init; } = "";
    public bool IsRoot { get; init; }
    public string User { get; init; } = "";
    public int CpuCount { get; init; }
    public string CpuModel { get; init; } = "";
    public TimeSpan Uptime { get; init; }
    public IReadOnlyList<DiskUsage> Disks { get; init; } = [];
    public IReadOnlyList<NetInterface> Interfaces { get; init; } = [];
    /// <summary>Units systemd lists as failed (empty without systemd).</summary>
    public IReadOnlyList<string> FailedUnits { get; init; } = [];
    public bool HasSystemd { get; init; }
    public bool HasDocker { get; init; }

    public bool IsLinux => Kernel.Equals("Linux", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One reading of the kernel's counters (<see cref="LinuxStats.SampleCommand"/>); two of them give rates (<see cref="LinuxStats.Rates"/>).</summary>
public sealed record ProcSample
{
    /// <summary>Seconds since boot (/proc/uptime): the clock the rates use, so network lag between readings doesn't skew them.</summary>
    public double Uptime { get; init; }
    public long CpuTotal { get; init; }
    public long CpuIdle { get; init; }
    public long MemTotalKb { get; init; }
    public long MemAvailableKb { get; init; }
    public long SwapTotalKb { get; init; }
    public long SwapFreeKb { get; init; }
    /// <summary>Bytes received and sent by every interface but loopback.</summary>
    public long NetRx { get; init; }
    public long NetTx { get; init; }
    /// <summary>Bytes read and written by whole disks (partitions, device-mapper, md and loop devices are not counted twice).</summary>
    public long DiskRead { get; init; }
    public long DiskWrite { get; init; }
    public double Load1 { get; init; }
    public double Load5 { get; init; }
    public double Load15 { get; init; }

    public double MemUsedPercent => MemTotalKb <= 0 ? 0 : 100.0 * (MemTotalKb - MemAvailableKb) / MemTotalKb;
    public double SwapUsedPercent => SwapTotalKb <= 0 ? 0 : 100.0 * (SwapTotalKb - SwapFreeKb) / SwapTotalKb;
}

/// <summary>What changed between two samples, per second.</summary>
public readonly record struct ProcRates(double CpuPercent, double NetRxPerSec, double NetTxPerSec, double DiskReadPerSec, double DiskWritePerSec);

public enum OpsSeverity { Ok, Warning, Critical }

/// <summary>A line of the health summary; <see cref="Section"/> is where to look (0 Overview, 1 Services, …).</summary>
public sealed record OpsFinding(OpsSeverity Severity, string Title, string Detail, int Section = 0);

/// <summary>The commands that read a Linux host's state, and their parsers (pure: tested against captured output).</summary>
public static class LinuxStats
{
    const string Marker = "@@";

    /// <summary>
    /// One exec for the overview: kernel, os-release, user, CPU, uptime, filesystems, addresses, failed units and whether docker is
    /// there. Sections start with an "@@name" line; a shell that isn't POSIX (Windows) prints none, which reads as not Linux.
    /// </summary>
    public const string FactsCommand =
        "export LC_ALL=C; echo @@uname; uname -srm; echo @@os; cat /etc/os-release 2>/dev/null; echo @@id; id -u; id -un; echo @@host; hostname; " +
        "echo @@cpu; nproc 2>/dev/null; grep -m1 'model name' /proc/cpuinfo 2>/dev/null; echo @@uptime; cat /proc/uptime 2>/dev/null; " +
        "echo @@df; df -PTk -x tmpfs -x devtmpfs -x squashfs -x overlay -x efivarfs 2>/dev/null; echo @@ip; ip -o addr show 2>/dev/null; " +
        "echo @@systemd; command -v systemctl >/dev/null && echo yes && systemctl list-units --failed --no-legend --plain --no-pager 2>/dev/null; " +
        "echo @@docker; command -v docker";

    /// <summary>One exec per chart sample: the counter files the charts diff.</summary>
    public const string SampleCommand = "for f in uptime stat meminfo net/dev diskstats loadavg; do echo \"@@$f\"; cat /proc/$f 2>/dev/null; done";

    /// <summary>"@@name" sections of a batched command's output.</summary>
    public static Dictionary<string, List<string>> Sections(string output)
    {
        Dictionary<string, List<string>> sections = new(StringComparer.Ordinal);
        List<string>? current = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith(Marker, StringComparison.Ordinal) && line.Length > 2 && !line.Contains(' ', StringComparison.Ordinal))
                sections[line[2..]] = current = [];
            else current?.Add(line);
        }
        return sections;
    }

    static IEnumerable<string> Lines(Dictionary<string, List<string>> s, string name) =>
        s.TryGetValue(name, out var lines) ? lines.Where(l => l.Length > 0) : [];

    public static LinuxFacts ParseFacts(string output)
    {
        var s = Sections(output);
        var uname = Lines(s, "uname").FirstOrDefault()?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var os = Lines(s, "os").Select(l => l.Split('=', 2)).Where(p => p.Length == 2).GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.First()[1].Trim('"'));
        var id = Lines(s, "id").ToList();
        var cpu = Lines(s, "cpu").ToList();
        var systemd = Lines(s, "systemd").ToList();
        return new LinuxFacts
        {
            Kernel = uname.ElementAtOrDefault(0) ?? "",
            KernelRelease = uname.ElementAtOrDefault(1) ?? "",
            Machine = uname.ElementAtOrDefault(2) ?? "",
            OsName = os.GetValueOrDefault("PRETTY_NAME") ?? os.GetValueOrDefault("NAME") ?? "",
            HostName = Lines(s, "host").FirstOrDefault() ?? "",
            IsRoot = id.ElementAtOrDefault(0)?.Trim() == "0",
            User = id.ElementAtOrDefault(1)?.Trim() ?? "",
            CpuCount = cpu.Count > 0 && int.TryParse(cpu[0].Trim(), CultureInfo.InvariantCulture, out var n) ? n : 0,
            CpuModel = cpu.FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2).ElementAtOrDefault(1)?.Trim() ?? "",
            Uptime = TimeSpan.FromSeconds(Lines(s, "uptime").FirstOrDefault() is { } u ? Num(u.Split(' ')[0]) : 0),
            Disks = ParseDf(Lines(s, "df")),
            Interfaces = ParseIpAddr(Lines(s, "ip")),
            HasSystemd = systemd.FirstOrDefault() == "yes",
            FailedUnits = [.. systemd.Skip(1).Select(l => l.TrimStart('●', '*', ' ').Split(' ', 2)[0]).Where(u => u.Length > 0)],
            HasDocker = Lines(s, "docker").Any(l => l.Contains("docker", StringComparison.Ordinal)),
        };
    }

    /// <summary><c>df -PTk</c>: Filesystem Type 1024-blocks Used Available Capacity Mounted-on (the mount point may hold spaces).</summary>
    public static List<DiskUsage> ParseDf(IEnumerable<string> lines)
    {
        List<DiskUsage> disks = [];
        foreach (var line in lines)
        {
            var f = line.Split(' ', 7, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 7 || !long.TryParse(f[2], CultureInfo.InvariantCulture, out var size)) continue; // the header
            disks.Add(new DiskUsage(f[0], f[1], size, Long(f[3]), Long(f[4]), (int)Long(f[5].TrimEnd('%')), f[6].Trim()));
        }
        return disks;
    }

    /// <summary><c>ip -o addr show</c>: "2: eth0    inet 10.0.0.5/24 brd … scope global eth0\ …", one line per address.</summary>
    public static List<NetInterface> ParseIpAddr(IEnumerable<string> lines)
    {
        List<(string Name, List<string> Addresses)> found = [];
        foreach (var line in lines)
        {
            var f = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 4 || f[2] is not ("inet" or "inet6")) continue;
            var name = f[1].TrimEnd(':');
            if (name == "lo") continue;
            var entry = found.FirstOrDefault(x => x.Name == name);
            if (entry.Name is null) found.Add(entry = (name, []));
            entry.Addresses.Add(f[3]);
        }
        return [.. found.Select(x => new NetInterface(x.Name, x.Addresses))];
    }

    public static ProcSample ParseSample(string output)
    {
        var s = Sections(output);
        long cpuTotal = 0, cpuIdle = 0;
        if (Lines(s, "stat").FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal)) is { } cpu)
        {
            // user nice system idle iowait irq softirq steal (guest and guest_nice are already in user and nice)
            var f = cpu.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(Long).ToArray();
            cpuTotal = f.Sum();
            cpuIdle = f.ElementAtOrDefault(3) + f.ElementAtOrDefault(4);
        }
        var mem = Lines(s, "meminfo").Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => Long(g.First()[1].Replace("kB", "", StringComparison.Ordinal).Trim()));
        long rx = 0, tx = 0;
        foreach (var line in Lines(s, "net/dev"))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0 || line.Contains('|', StringComparison.Ordinal)) continue;
            if (line[..colon].Trim() == "lo") continue;
            var f = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 9) continue;
            rx += Long(f[0]);
            tx += Long(f[8]);
        }
        var disks = Lines(s, "diskstats").Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(f => f.Length >= 10).ToList();
        var names = disks.Select(f => f[2]).ToHashSet(StringComparer.Ordinal);
        long read = 0, written = 0;
        foreach (var f in disks)
        {
            var name = f[2];
            if (name.StartsWith("loop", StringComparison.Ordinal) || name.StartsWith("ram", StringComparison.Ordinal) || name.StartsWith("dm-", StringComparison.Ordinal)
                || name.StartsWith("md", StringComparison.Ordinal) || name.StartsWith("sr", StringComparison.Ordinal) || name.StartsWith("zram", StringComparison.Ordinal))
                continue;
            if (IsPartition(name, names)) continue;
            read += Long(f[5]) * 512; // sectors are always 512 bytes in diskstats
            written += Long(f[9]) * 512;
        }
        var load = Lines(s, "loadavg").FirstOrDefault()?.Split(' ') ?? [];
        return new ProcSample
        {
            Uptime = Lines(s, "uptime").FirstOrDefault() is { } u ? Num(u.Split(' ')[0]) : 0,
            CpuTotal = cpuTotal,
            CpuIdle = cpuIdle,
            MemTotalKb = mem.GetValueOrDefault("MemTotal"),
            MemAvailableKb = mem.TryGetValue("MemAvailable", out var avail) ? avail : mem.GetValueOrDefault("MemFree") + mem.GetValueOrDefault("Buffers") + mem.GetValueOrDefault("Cached"),
            SwapTotalKb = mem.GetValueOrDefault("SwapTotal"),
            SwapFreeKb = mem.GetValueOrDefault("SwapFree"),
            NetRx = rx,
            NetTx = tx,
            DiskRead = read,
            DiskWrite = written,
            Load1 = Num(load.ElementAtOrDefault(0)),
            Load5 = Num(load.ElementAtOrDefault(1)),
            Load15 = Num(load.ElementAtOrDefault(2)),
        };
    }

    /// <summary>sda1 of sda, nvme0n1p2 of nvme0n1, mmcblk0p1 of mmcblk0: a name that is another device's name plus a partition number.</summary>
    static bool IsPartition(string name, HashSet<string> names)
    {
        var end = name.Length;
        while (end > 0 && char.IsAsciiDigit(name[end - 1])) end--;
        if (end == name.Length || end == 0) return false;
        var parent = name[..end];
        return names.Contains(parent) || parent.EndsWith('p') && names.Contains(parent[..^1]);
    }

    /// <summary>Per-second rates between two samples; counters that went backwards (a reset, an interface gone) count as zero.</summary>
    public static ProcRates Rates(ProcSample before, ProcSample after)
    {
        var dt = after.Uptime - before.Uptime;
        if (dt <= 0) return default;
        var total = after.CpuTotal - before.CpuTotal;
        var busy = total - (after.CpuIdle - before.CpuIdle);
        return new ProcRates(
            total <= 0 ? 0 : Math.Clamp(100.0 * busy / total, 0, 100),
            Math.Max(0, after.NetRx - before.NetRx) / dt,
            Math.Max(0, after.NetTx - before.NetTx) / dt,
            Math.Max(0, after.DiskRead - before.DiskRead) / dt,
            Math.Max(0, after.DiskWrite - before.DiskWrite) / dt);
    }

    /// <summary>The health summary: full disks, load over the CPU count, swap pressure, little memory left, failed units.</summary>
    public static List<OpsFinding> Assess(LinuxFacts facts, ProcSample? sample)
    {
        List<OpsFinding> found = [];
        foreach (var d in facts.Disks.Where(d => d.UsePercent >= 90).OrderByDescending(d => d.UsePercent))
            found.Add(new(d.UsePercent >= 95 ? OpsSeverity.Critical : OpsSeverity.Warning, $"{d.Mount} is {d.UsePercent} % full",
                $"{Kb(d.AvailableKb)} free of {Kb(d.SizeKb)} on {d.Filesystem}."));
        if (sample is not null && facts.CpuCount > 0)
        {
            var perCpu = sample.Load5 / facts.CpuCount;
            if (perCpu >= 1)
                found.Add(new(perCpu >= 2 ? OpsSeverity.Critical : OpsSeverity.Warning, "High load",
                    $"Load {sample.Load1:0.00} / {sample.Load5:0.00} / {sample.Load15:0.00} on {facts.CpuCount} CPUs: more work is waiting than the CPUs run.", 2));
            if (sample.SwapTotalKb > 0 && sample.SwapUsedPercent >= 50)
                found.Add(new(sample.SwapUsedPercent >= 80 ? OpsSeverity.Critical : OpsSeverity.Warning, $"Swap {sample.SwapUsedPercent:0} % used",
                    $"{Kb(sample.SwapTotalKb - sample.SwapFreeKb)} of {Kb(sample.SwapTotalKb)} swapped out: memory is short.", 2));
            if (sample.MemTotalKb > 0 && sample.MemAvailableKb * 10 < sample.MemTotalKb)
                found.Add(new(OpsSeverity.Warning, "Memory nearly exhausted", $"{Kb(sample.MemAvailableKb)} available of {Kb(sample.MemTotalKb)}.", 2));
        }
        if (facts.FailedUnits.Count > 0)
            found.Add(new(OpsSeverity.Critical, facts.FailedUnits.Count == 1 ? "1 failed unit" : $"{facts.FailedUnits.Count} failed units",
                string.Join(", ", facts.FailedUnits.Take(8)) + (facts.FailedUnits.Count > 8 ? ", …" : ""), 1));
        if (found.Count == 0) found.Add(new(OpsSeverity.Ok, "Healthy", "Disks under 90 %, load under the CPU count, no swap pressure, no failed units."));
        return found;
    }

    /// <summary>"1.5 GB" from kibibytes.</summary>
    public static string Kb(long kb) => Bytes(kb * 1024.0);

    public static string Bytes(double bytes) => bytes switch
    {
        >= 1L << 40 => (bytes / (1L << 40)).ToString("0.0 'TB'", CultureInfo.CurrentCulture),
        >= 1L << 30 => (bytes / (1L << 30)).ToString("0.0 'GB'", CultureInfo.CurrentCulture),
        >= 1L << 20 => (bytes / (1L << 20)).ToString("0.0 'MB'", CultureInfo.CurrentCulture),
        >= 1L << 10 => (bytes / (1L << 10)).ToString("0 'KB'", CultureInfo.CurrentCulture),
        _ => bytes.ToString("0", CultureInfo.CurrentCulture) + " B",
    };

    /// <summary>"12 d 3 h", "3 h 4 min", "5 min".</summary>
    public static string Duration(TimeSpan t) => t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{(int)t.TotalMinutes} min";

    internal static long Long(string? s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    internal static double Num(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
