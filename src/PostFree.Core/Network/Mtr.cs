using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;

namespace PostFree.Core.Network;

/// <summary>A hop of <see cref="Mtr"/> after some rounds: who answers at that TTL and how (loss and round-trip times).</summary>
public sealed record MtrHop(int Ttl, string? Address, string? HostName, int Sent, int Received, double? LastMs, double? AvgMs, double? BestMs, double? WorstMs)
{
    public double LossPercent => Sent == 0 ? 0 : 100.0 * (Sent - Received) / Sent;
}

/// <summary>
/// Continuous traceroute (as mtr): every round probes every hop at once (ICMP echo with TTL 1..n) and adds to each hop's loss
/// and times, so a lossy or slow link shows up hop by hop. The path length is learned in the first rounds.
/// </summary>
public static class Mtr
{
    sealed class Stats
    {
        public IPAddress? Address;
        public int Sent, Received;
        public double? Last, Best, Worst;
        public double Sum;
    }

    /// <summary>Runs <paramref name="rounds"/> rounds (0: until <paramref name="ct"/> is cancelled), reporting every hop after each.</summary>
    public static async Task<IReadOnlyList<MtrHop>> RunAsync(string host, int rounds = 0, int intervalMs = 1000, int maxHops = 30, int timeoutMs = 1000,
        IProgress<IReadOnlyList<MtrHop>>? progress = null, CancellationToken ct = default)
    {
        var target = await HostTools.ResolveAsync(host, ct).ConfigureAwait(false);
        maxHops = Math.Clamp(maxHops, 1, 64);
        var stats = Enumerable.Range(0, maxHops).Select(_ => new Stats()).ToArray();
        var names = new ConcurrentDictionary<IPAddress, Task<string?>>();
        var hops = maxHops; // the destination's TTL once it answers
        IReadOnlyList<MtrHop> snapshot = [];
        for (var round = 0; rounds <= 0 || round < rounds; round++)
        {
            if (round > 0) await Task.Delay(Math.Max(intervalMs, 100), ct).ConfigureAwait(false);
            var replies = await Task.WhenAll(Enumerable.Range(1, hops).Select(ttl => Traceroute.ProbeAsync(target, ttl, timeoutMs, ct))).ConfigureAwait(false);
            var destination = Array.FindIndex(replies, r => r.Status == IPStatus.Success || target.Equals(r.Address));
            if (destination >= 0) hops = destination + 1;
            for (var i = 0; i < hops; i++)
            {
                var (address, _, ms) = replies[i];
                var s = stats[i];
                s.Sent++;
                if (address is null) continue;
                s.Received++;
                s.Address = address;
                s.Last = ms;
                s.Sum += ms;
                s.Best = s.Best is null ? ms : Math.Min(s.Best.Value, ms);
                s.Worst = s.Worst is null ? ms : Math.Max(s.Worst.Value, ms);
                _ = names.GetOrAdd(address, a => Traceroute.ReverseAsync(a, ct));
            }
            // Silent TTLs past the last one that ever answered are noise (the destination drops ping): one is kept as "*".
            var shown = Math.Min(hops, Array.FindLastIndex(stats, hops - 1, hops, s => s.Received > 0) + 2);
            snapshot = [.. stats.Take(shown).Select((s, i) => new MtrHop(i + 1, s.Address?.ToString(),
                s.Address is not null && names.TryGetValue(s.Address, out var n) && n.IsCompletedSuccessfully ? n.Result : null,
                s.Sent, s.Received, s.Last, s.Received == 0 ? null : s.Sum / s.Received, s.Best, s.Worst))];
            progress?.Report(snapshot);
        }
        return snapshot;
    }
}
