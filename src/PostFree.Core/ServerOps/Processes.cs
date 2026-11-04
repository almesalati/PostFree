using System.Text.RegularExpressions;

namespace PostFree.Core.ServerOps;

/// <summary>A process: <see cref="Cpu"/> is the share of one CPU since the previous reading (as top shows it; ps's lifetime average on the first).</summary>
public sealed record RemoteProcess(int Pid, int Ppid, string User, double Cpu, double Mem, long RssKb, string Command)
{
    /// <summary>CPU ticks so far (utime + stime of /proc/[pid]/stat), for the next reading's <see cref="Cpu"/>.</summary>
    public long Ticks { get; init; }
}

/// <summary>A listening socket (<c>ss -tulpn</c>).</summary>
public sealed record ListeningSocket(string Protocol, string State, string Address, int Port, string Process, int? Pid)
{
    /// <summary>"127.0.0.1:5432", "[::]:22".</summary>
    public string Local => Address.Contains(':', StringComparison.Ordinal) && !Address.StartsWith('[') ? $"[{Address}]:{Port}" : $"{Address}:{Port}";

    public bool IsTcp => Protocol.StartsWith("tcp", StringComparison.Ordinal);

    /// <summary>Where a tunnel from here reaches it on the server: loopback for wildcard and loopback listeners, else its own address.</summary>
    public string TunnelHost => Address is "*" or "0.0.0.0" or "[::]" or "::" or "127.0.0.1" or "::1" or "[::1]" || Address.StartsWith("127.", StringComparison.Ordinal)
        ? "127.0.0.1" : Address.Trim('[', ']');
}

public static partial class Processes
{
    /// <summary>
    /// ps for owner, memory and the command line; /proc/[pid]/stat for CPU ticks, with the uptime and clock rate that turn two
    /// readings into a CPU share.
    /// </summary>
    public const string ListCommand =
        "export LC_ALL=C; ps -eww -o pid=,ppid=,user:32=,pcpu=,pmem=,rss=,args= 2>/dev/null || ps -eo pid=,ppid=,user=,pcpu=,pmem=,rss=,args=; " +
        "echo @@uptime; cat /proc/uptime; echo @@hz; getconf CLK_TCK 2>/dev/null || echo 100; echo @@stat; cat /proc/[0-9]*/stat 2>/dev/null";

    /// <summary>One snapshot of the process table: the processes and the clock the CPU shares come from.</summary>
    public sealed record Snapshot(IReadOnlyList<RemoteProcess> Processes, double Uptime, int Hz);

    /// <summary>Parses <see cref="ListCommand"/> output; <paramref name="previous"/> (the last snapshot) turns tick counts into CPU shares.</summary>
    public static Snapshot Parse(string output, Snapshot? previous = null)
    {
        var s = LinuxStats.Sections("@@ps\n" + output);
        var uptime = s.GetValueOrDefault("uptime", []).FirstOrDefault() is { } u ? LinuxStats.Num(u.Split(' ')[0]) : 0;
        var hz = (int)LinuxStats.Long(s.GetValueOrDefault("hz", []).FirstOrDefault()?.Trim());
        if (hz <= 0) hz = 100;
        Dictionary<int, long> ticks = [];
        foreach (var line in s.GetValueOrDefault("stat", []))
        {
            // pid (comm) state ppid … utime(14) stime(15): comm may hold spaces and parentheses, so fields count from the last ')'.
            var close = line.LastIndexOf(')');
            if (close < 0) continue;
            var f = line[(close + 2)..].Split(' ');
            if (f.Length > 12 && int.TryParse(line.AsSpan(0, line.IndexOf(' ')), out var pid)) ticks[pid] = LinuxStats.Long(f[11]) + LinuxStats.Long(f[12]);
        }
        var before = previous?.Processes.ToDictionary(p => p.Pid);
        var dt = previous is null ? 0 : uptime - previous.Uptime;
        List<RemoteProcess> list = [];
        foreach (var line in s["ps"])
        {
            var f = line.Split(' ', 7, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 6 || !int.TryParse(f[0], out var pid)) continue;
            var t = ticks.GetValueOrDefault(pid);
            var cpu = LinuxStats.Num(f[3]);
            if (dt > 0 && before!.TryGetValue(pid, out var was) && t >= was.Ticks) cpu = 100.0 * (t - was.Ticks) / hz / dt;
            list.Add(new RemoteProcess(pid, (int)LinuxStats.Long(f[1]), f[2], Math.Round(cpu, 1), LinuxStats.Num(f[4]), LinuxStats.Long(f[5]), f.Length > 6 ? f[6] : "") { Ticks = t });
        }
        return new Snapshot(list, uptime, hz);
    }

    /// <summary>
    /// The tree order: roots (no parent in the list) first, each followed by its children, depth-first; siblings in
    /// <paramref name="order"/>. With <paramref name="keep"/>, only those and their ancestors (a filter keeps the path to a match).
    /// </summary>
    public static List<(RemoteProcess Process, int Depth)> Tree(IReadOnlyList<RemoteProcess> processes, Comparison<RemoteProcess> order, Func<RemoteProcess, bool>? keep = null)
    {
        var byPid = processes.ToDictionary(p => p.Pid);
        var children = processes.Where(p => p.Pid != p.Ppid && byPid.ContainsKey(p.Ppid)).GroupBy(p => p.Ppid).ToDictionary(g => g.Key, g => g.ToList());
        HashSet<int>? visible = null;
        if (keep is not null)
        {
            visible = [];
            foreach (var p in processes.Where(keep))
                for (var c = p; c is not null && visible.Add(c.Pid); c = byPid.GetValueOrDefault(c.Ppid)) { }
        }
        List<(RemoteProcess, int)> rows = [];
        HashSet<int> seen = [];
        var roots = processes.Where(p => p.Pid == p.Ppid || !byPid.ContainsKey(p.Ppid)).ToList();
        roots.Sort(order);
        foreach (var r in roots) Walk(r, 0);
        return rows;

        void Walk(RemoteProcess p, int depth)
        {
            if (visible is not null && !visible.Contains(p.Pid) || !seen.Add(p.Pid)) return;
            rows.Add((p, depth));
            if (!children.TryGetValue(p.Pid, out var kids)) return;
            kids.Sort(order);
            foreach (var k in kids) Walk(k, depth + 1);
        }
    }

    public static readonly string[] Signals = ["TERM", "KILL", "HUP", "INT"];

    public static string KillCommand(int pid, string signal) =>
        Array.IndexOf(Signals, signal) < 0 ? throw new ArgumentException($"Unknown signal {signal}.", nameof(signal)) : $"kill -{signal} {pid}";

    // ---- listening sockets ----

    /// <summary>Listening TCP and UDP sockets with their processes (ss without -H prints a header, which is skipped).</summary>
    public const string SocketsCommand = "ss -tulpnH 2>/dev/null || ss -tulpn";

    [GeneratedRegex("""\("([^"]+)",pid=(\d+)""")]
    private static partial Regex UsersRegex();

    /// <summary>"tcp LISTEN 0 4096 127.0.0.53%lo:53 0.0.0.0:* users:(("systemd-resolve",pid=623,fd=14))".</summary>
    public static List<ListeningSocket> ParseSockets(string output)
    {
        List<ListeningSocket> list = [];
        foreach (var raw in output.Split('\n'))
        {
            var f = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 5 || f[0] is "Netid" or "State") continue;
            // With -tu both Netid and State columns are there; a single-protocol ss leaves Netid out.
            var hasNetid = f[0] is "tcp" or "udp" or "tcp6" or "udp6" or "sctp";
            var (proto, state, local, rest) = hasNetid ? (f[0], f[1], f[4], 6) : ("tcp", f[0], f[3], 5);
            var colon = local.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(local.AsSpan(colon + 1), out var port)) continue;
            var address = local[..colon];
            if (address.IndexOf('%') is var pct and > 0) address = address[..pct]; // 127.0.0.53%lo
            var users = string.Join(' ', f.Skip(rest));
            var m = UsersRegex().Matches(users);
            var names = string.Join(", ", m.Select(x => x.Groups[1].Value).Distinct());
            list.Add(new(proto, state, address, port, names, m.Count > 0 ? int.Parse(m[0].Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) : null));
        }
        return [.. list.OrderBy(s => s.Port).ThenBy(s => s.Protocol, StringComparer.Ordinal)];
    }
}
