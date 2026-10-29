using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PostFree.Core.Network;

/// <summary>Finds the devices on the local IPv4 networks: ping/TCP sweep, ARP cache, reverse DNS, NetBIOS, mDNS, SSDP and a
/// port probe, all with bounded concurrency and short timeouts.</summary>
public static class LanScanner
{
    /// <summary>Ports probed on every device found (when <see cref="LanScanOptions.Ports"/> is null): remote access, file
    /// sharing, printing, cameras, casting, IoT brokers, web UIs and Apple's sync port.</summary>
    public static IReadOnlyList<int> DefaultPorts { get; } =
        [22, 53, 80, 139, 443, 445, 515, 548, 554, 631, 1883, 3389, 5000, 5900, 8008, 8009, 8080, 8443, 9100, 62078];

    /// <summary>Every local IPv4 subnet ("192.168.1.0/24") with its adapter name; the ones a default scan covers
    /// (<see cref="DefaultAdapters"/>) first.</summary>
    public static IReadOnlyList<(string Subnet, string Interface)> LocalSubnets()
    {
        var adapters = LanUtil.LocalAdapters();
        var scanned = DefaultAdapters(adapters);
        return [.. scanned.Concat(adapters.Except(scanned)).Select(a => (a.Cidr, a.Name)).Distinct()];
    }

    /// <summary>What a scan without <see cref="LanScanOptions.Subnets"/> covers: the adapters with a gateway when any has one, so
    /// host-only switches (Hyper-V, WSL, Docker: large, gateway-less, empty) don't add thousands of silent addresses; else all.</summary>
    internal static IReadOnlyList<LanUtil.LocalAdapter> DefaultAdapters(IReadOnlyList<LanUtil.LocalAdapter> adapters) =>
        adapters.Any(a => a.Gateways.Count > 0) ? [.. adapters.Where(a => a.Gateways.Count > 0)] : adapters;

    /// <summary>Scans <see cref="LanScanOptions.Subnets"/> (default: every local subnet, capped to
    /// <see cref="LanScanOptions.MaxHosts"/> around this machine, plus <see cref="LanScanOptions.AlsoScan"/>) and returns the
    /// devices found, sorted by address. Throws <see cref="ArgumentException"/> for a malformed target or one over 4096 addresses.</summary>
    public static async Task<IReadOnlyList<LanDevice>> ScanAsync(LanScanOptions options, IProgress<LanScanProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var adapters = LanUtil.LocalAdapters();
        var targets = Targets(options, adapters);
        var scan = new Scan(options, adapters, targets, progress);
        return await scan.RunAsync(ct).ConfigureAwait(false);
    }

    internal static uint[] Targets(LanScanOptions o, IReadOnlyList<LanUtil.LocalAdapter> adapters)
    {
        List<(uint First, uint Last)> ranges = [];
        if (o.Subnets is { Count: > 0 } subnets) foreach (var s in subnets) ranges.Add(LanUtil.ParseTarget(s));
        else
        {
            foreach (var a in DefaultAdapters(adapters)) ranges.Add(LanUtil.CapAround(a.Ip, a.Prefix, o.MaxHosts));
            foreach (var s in o.AlsoScan ?? []) ranges.Add(LanUtil.ParseTarget(s));
        }
        HashSet<uint> set = [];
        foreach (var (first, last) in ranges)
            for (var ip = (ulong)first; ip <= last; ip++) set.Add((uint)ip);
        var array = set.ToArray();
        Array.Sort(array);
        return array;
    }

    /// <summary>What is known about one address; every member is guarded by <see cref="Gate"/>.</summary>
    sealed class Found(uint ip, string iface)
    {
        public readonly Lock Gate = new();
        public uint Ip { get; } = ip;
        public string? Mac, Dns, MdnsHost, NetBiosName, Friendly, Manufacturer;
        public double? Rtt;
        public bool IsGateway, IsSelf;
        public readonly SortedSet<int> Ports = [];
        readonly List<string> _sources = [];
        readonly List<string> _services = [];
        readonly DateTimeOffset _seen = DateTimeOffset.Now;

        public void AddSource(string s)
        {
            if (!_sources.Contains(s)) _sources.Add(s);
        }

        public void Merge(NameInfo n, string source, bool netBios = false)
        {
            if (netBios) NetBiosName ??= n.Host;
            else MdnsHost ??= n.Host;
            Friendly ??= n.Friendly;
            Manufacturer ??= n.Manufacturer;
            Mac ??= n.Mac;
            foreach (var s in n.Services)
                if (!_services.Contains(s, StringComparer.OrdinalIgnoreCase)) _services.Add(s);
            AddSource(source);
        }

        /// <summary>A snapshot; call under <see cref="Gate"/>.</summary>
        public LanDevice ToDevice()
        {
            var vendor = OuiVendors.Lookup(Mac);
            if ((vendor is null || vendor == OuiVendors.Randomized) && Manufacturer is not null) vendor = Manufacturer;
            var device = new LanDevice(LanUtil.Format(Ip), Mac, vendor, Dns ?? MdnsHost ?? NetBiosName ?? Friendly, DeviceKind.Unknown,
                [.. Ports], Rtt, IsGateway, IsSelf, iface, null, [.. _sources], _seen) { Services = [.. _services] };
            return device with { Kind = DeviceClassifier.Classify(device) };
        }
    }

    sealed class Scan(LanScanOptions o, List<LanUtil.LocalAdapter> adapters, uint[] targets, IProgress<LanScanProgress>? progress)
    {
        const int NameWindowMs = 1500, NetBiosWindowMs = 1000, ReverseDnsTimeoutMs = 1000;
        const long ReportIntervalMs = 50; // at most ~20 throttled reports a second
        const int TcpGraceMs = 100;
        static readonly int[] AlivePorts = [80, 443, 445, 22, 62078];
        static readonly byte[] PingPayload = new byte[32];

        readonly ConcurrentDictionary<uint, Found> _found = new();
        readonly HashSet<uint> _targets = [.. targets];
        readonly HashSet<uint> _gateways = [.. adapters.SelectMany(a => a.Gateways)];
        readonly Dictionary<uint, LanUtil.LocalAdapter> _self = adapters.GroupBy(a => a.Ip).ToDictionary(g => g.Key, g => g.First());
        readonly ConcurrentBag<Ping> _pings = [];
        readonly int _timeout = Math.Max(50, o.TimeoutMs);
        readonly ParallelOptions _parallel = new() { MaxDegreeOfParallelism = Math.Max(1, o.Concurrency) };
        long _lastReport = -ReportIntervalMs;
        int _scanned;
        readonly Stopwatch _clock = Stopwatch.StartNew();

        public async Task<IReadOnlyList<LanDevice>> RunAsync(CancellationToken ct)
        {
            _parallel.CancellationToken = ct;
            // Adapters the targets live on: mDNS and SSDP are asked from each, while the sweep runs.
            var locals = adapters.Where(a => targets.Any(a.Contains)).Select(a => a.Ip).Distinct().ToList();
            var mdns = o.UseMdns && locals.Count > 0 ? LanNames.MdnsAsync(locals, NameWindowMs, ct) : Task.FromResult(new Dictionary<uint, NameInfo>());
            var ssdp = o.UseSsdp && locals.Count > 0 ? LanNames.SsdpAsync(locals, NameWindowMs, ct) : Task.FromResult(new Dictionary<uint, NameInfo>());
            try
            {
                foreach (var ip in _self.Keys) if (_targets.Contains(ip)) Report(Add(ip, out _), true);
                await SweepAsync(ct).ConfigureAwait(false);
                await RetryAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                while (_pings.TryTake(out var p)) p.Dispose();
            }

            foreach (var (ip, mac) in await LanUtil.ReadArpCacheAsync(ct).ConfigureAwait(false))
            {
                if (!_targets.Contains(ip)) continue;
                var f = Add(ip, out var isNew);
                lock (f.Gate)
                {
                    f.Mac ??= mac;
                    f.AddSource("arp");
                }
                Report(f, isNew);
            }

            MergeNames(await mdns.ConfigureAwait(false), "mdns");
            MergeNames(await ssdp.ConfigureAwait(false), "ssdp");

            var all = _found.Values.ToArray();
            await Task.WhenAll(
                PortsAsync(all, ct),
                o.ResolveNames ? ReverseDnsAsync(all, ct) : Task.CompletedTask,
                o.ResolveNames ? NetBiosAsync(all, ct) : Task.CompletedTask).ConfigureAwait(false);

            List<LanDevice> result = new(_found.Count);
            foreach (var f in _found.Values.OrderBy(f => f.Ip))
                lock (f.Gate) result.Add(f.ToDevice());
            progress?.Report(new LanScanProgress(targets.Length, targets.Length, null));
            return result;
        }

        Found Add(uint ip, out bool isNew)
        {
            if (_found.TryGetValue(ip, out var existing))
            {
                isNew = false;
                return existing;
            }
            var iface = adapters.FirstOrDefault(a => a.Contains(ip))?.Name ?? "";
            var f = new Found(ip, iface) { IsGateway = _gateways.Contains(ip) };
            if (_self.TryGetValue(ip, out var self))
            {
                f.IsSelf = true;
                f.Mac = self.Mac;
            }
            isNew = _found.TryAdd(ip, f);
            return isNew ? f : _found[ip];
        }

        /// <summary>Reports a new device at once, anything else at most every <see cref="ReportIntervalMs"/>.</summary>
        void Report(Found? f, bool force)
        {
            if (progress is null) return;
            var now = _clock.ElapsedMilliseconds;
            if (force) Interlocked.Exchange(ref _lastReport, now);
            else
            {
                var last = Interlocked.Read(ref _lastReport);
                if (now - last < ReportIntervalMs || Interlocked.CompareExchange(ref _lastReport, now, last) != last) return;
            }
            LanDevice? device = null;
            if (f is not null) lock (f.Gate) device = f.ToDevice();
            progress.Report(new LanScanProgress(Volatile.Read(ref _scanned), targets.Length, device));
        }

        async Task SweepAsync(CancellationToken ct)
        {
            // Subnets with a gateway first: the real LAN shows up before host-only VM switches are swept.
            var order = (uint[])targets.Clone();
            var ranks = Array.ConvertAll(order, ip => adapters.Any(a => a.Gateways.Count > 0 && a.Contains(ip)) ? 0 : 1);
            Array.Sort(ranks, order);
            await Parallel.ForEachAsync(order, _parallel, async (ip, token) =>
            {
                var address = LanUtil.ToIp(ip);
                // The TCP fallback runs alongside the ping, so a silent host costs one timeout, not two.
                using var tcpCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                tcpCts.CancelAfter(_timeout);
                var tcp = AnyTcpAsync(address, tcpCts.Token);
                var rtt = await PingAsync(address, token).ConfigureAwait(false);
                if (rtt is not null) await tcpCts.CancelAsync().ConfigureAwait(false);
                var alive = await tcp.ConfigureAwait(false) || rtt is not null;
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref _scanned);
                if (!alive)
                {
                    Report(null, false);
                    return;
                }
                var f = Add(ip, out var isNew);
                lock (f.Gate)
                {
                    f.Rtt ??= rtt;
                    f.AddSource(rtt is not null ? "ping" : "port");
                }
                Report(f, isNew);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// A second, slower ping of every address the sweep didn't hear from, all at once: a phone or IoT device in Wi-Fi power
        /// save wakes only every few beacons and answers after the sweep's timeout. It also gives late ARP replies to the sweep
        /// time to land in the ARP cache, which is read next.
        /// </summary>
        async Task RetryAsync(CancellationToken ct)
        {
            var missing = Array.FindAll(targets, ip => !_found.ContainsKey(ip));
            if (missing.Length == 0) return;
            var timeout = Math.Max(1500, _timeout * 2);
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(512, o.Concurrency), CancellationToken = ct };
            await Parallel.ForEachAsync(missing, options, async (ip, token) =>
            {
                if (await PingAsync(LanUtil.ToIp(ip), token, timeout).ConfigureAwait(false) is not { } rtt) return;
                var f = Add(ip, out var isNew);
                lock (f.Gate)
                {
                    f.Rtt ??= rtt;
                    f.AddSource("ping");
                }
                Report(f, isNew);
            }).ConfigureAwait(false);
        }

        // NOTE: on Linux without raw-socket rights or ping_group_range, .NET's Ping runs the ping binary per call; the sweep then
        // leans on the TCP fallback and the ARP cache. Upgrade path: a shared unprivileged ICMP socket.
        async Task<double?> PingAsync(IPAddress address, CancellationToken ct, int timeoutMs = 0)
        {
            var ping = _pings.TryTake(out var p) ? p : new Ping();
            try
            {
                var reply = await ping.SendPingAsync(address, TimeSpan.FromMilliseconds(timeoutMs > 0 ? timeoutMs : _timeout), PingPayload, null, ct).ConfigureAwait(false);
                _pings.Add(ping);
                return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
            }
            catch (PingException)
            {
                ping.Dispose();
                return null;
            }
            catch
            {
                ping.Dispose();
                throw;
            }
        }

        /// <summary>For hosts that drop ICMP: any answer on a common port, even a refusal (RST), shows the host is there. Waits
        /// <see cref="TcpGraceMs"/> first so hosts that answer the ping at once get no SYNs; false once <paramref name="ct"/> fires.</summary>
        static async Task<bool> AnyTcpAsync(IPAddress address, CancellationToken ct)
        {
            try { await Task.Delay(TcpGraceMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var probes = new Task<bool>[AlivePorts.Length];
            for (var i = 0; i < probes.Length; i++) probes[i] = ConnectAsync(address, AlivePorts[i], refusedIsAlive: true, cts.Token);
            List<Task<bool>> pending = [.. probes];
            var alive = false;
            while (pending.Count > 0 && !alive)
            {
                var done = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(done);
                alive = await done.ConfigureAwait(false);
            }
            await cts.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(probes).ConfigureAwait(false);
            return alive;
        }

        static async Task<bool> ConnectAsync(IPAddress address, int port, bool refusedIsAlive, CancellationToken ct)
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                s.LingerState = new LingerOption(true, 0); // close with RST: no TIME_WAIT pile-up from thousands of probes
                await s.ConnectAsync(address, port, ct).ConfigureAwait(false);
                return true;
            }
            catch (SocketException e) { return refusedIsAlive && e.SocketErrorCode == SocketError.ConnectionRefused; }
            catch (OperationCanceledException) { return false; }
        }

        async Task PortsAsync(Found[] devices, CancellationToken ct)
        {
            var ports = o.Ports ?? DefaultPorts;
            if (ports.Count == 0 || devices.Length == 0) return;
            // NOTE: a device that answered ping gets 150 ms + 4 RTT per port (a LAN SYN-ACK or RST is back in milliseconds;
            // only filtered ports wait it out), others the full TimeoutMs. Upgrade path: retry filtered ports once.
            var probes = new (Found Device, int Port, int TimeoutMs)[devices.Length * ports.Count];
            var n = 0;
            foreach (var d in devices)
            {
                double? rtt;
                lock (d.Gate) rtt = d.Rtt;
                var timeout = rtt is double r ? Math.Clamp(150 + (int)(r * 4), 150, _timeout) : _timeout;
                foreach (var p in ports) probes[n++] = (d, p, timeout);
            }
            await Parallel.ForEachAsync(probes, _parallel, async (probe, token) =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(probe.TimeoutMs);
                if (!await ConnectAsync(LanUtil.ToIp(probe.Device.Ip), probe.Port, refusedIsAlive: false, cts.Token).ConfigureAwait(false)) return;
                token.ThrowIfCancellationRequested();
                lock (probe.Device.Gate)
                {
                    probe.Device.Ports.Add(probe.Port);
                    probe.Device.AddSource("port");
                }
                Report(probe.Device, false);
            }).ConfigureAwait(false);
        }

        async Task ReverseDnsAsync(Found[] devices, CancellationToken ct)
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(o.Concurrency, 1, 64), CancellationToken = ct };
            await Parallel.ForEachAsync(devices, options, async (f, token) =>
            {
                if (await LanNames.ReverseDnsAsync(f.Ip, ReverseDnsTimeoutMs, token).ConfigureAwait(false) is not { } name) return;
                lock (f.Gate) f.Dns = name;
                Report(f, false);
            }).ConfigureAwait(false);
        }

        async Task NetBiosAsync(Found[] devices, CancellationToken ct)
        {
            var answers = await LanNames.NetBiosAsync(devices.Select(d => d.Ip).ToHashSet(), NetBiosWindowMs, ct).ConfigureAwait(false);
            foreach (var (ip, info) in answers)
            {
                if (!_found.TryGetValue(ip, out var f)) continue;
                lock (f.Gate) f.Merge(info, "netbios", netBios: true);
                Report(f, false);
            }
        }

        void MergeNames(Dictionary<uint, NameInfo> answers, string source)
        {
            foreach (var (ip, info) in answers)
            {
                if (!_targets.Contains(ip)) continue;
                var f = Add(ip, out var isNew);
                lock (f.Gate) f.Merge(info, source);
                Report(f, isNew);
            }
        }
    }
}
