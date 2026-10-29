using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PostFree.Core.Network;

/// <summary>What a name source learned about one address.</summary>
sealed class NameInfo
{
    public string? Host, Friendly, Manufacturer, Mac;
    public List<string> Services { get; } = [];

    public void AddService(string? s)
    {
        s = s?.Trim();
        if (!string.IsNullOrEmpty(s) && !Services.Contains(s, StringComparer.OrdinalIgnoreCase)) Services.Add(s);
    }
}

/// <summary>Device names and services for <see cref="LanScanner"/>: reverse DNS, NetBIOS node status, mDNS and SSDP.</summary>
static class LanNames
{
    static readonly IPEndPoint MdnsGroup = new(IPAddress.Parse("224.0.0.251"), 5353);
    static readonly IPEndPoint SsdpGroup = new(IPAddress.Parse("239.255.255.250"), 1900);

    /// <summary>The mDNS service types asked for; <c>_services._dns-sd._udp</c> enumerates the rest.</summary>
    static readonly string[] MdnsQuestions =
    [
        "_services._dns-sd._udp.local", "_http._tcp.local", "_ipp._tcp.local", "_airplay._tcp.local", "_googlecast._tcp.local",
        "_raop._tcp.local", "_smb._tcp.local", "_device-info._tcp.local", "_hap._tcp.local",
    ];

    internal static readonly byte[] MSearch = Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: ssdp:all\r\n\r\n");

    // ---- reverse DNS ----

    public static async Task<string?> ReverseDnsAsync(uint ip, int timeoutMs, CancellationToken ct)
    {
        try
        {
            // The OS resolver can't always be cancelled; WaitAsync stops waiting on it.
            var entry = await Dns.GetHostEntryAsync(LanUtil.Format(ip), ct).WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
            var host = entry.HostName;
            return string.IsNullOrWhiteSpace(host) || IPAddress.TryParse(host, out _) ? null : host;
        }
        catch (Exception e) when (e is SocketException or TimeoutException or ArgumentException) { return null; }
    }

    // ---- NetBIOS (RFC 1002 node status) ----

    /// <summary>An NBSTAT query for the wildcard name "*".</summary>
    public static byte[] EncodeNetBiosQuery(ushort id)
    {
        var b = new byte[50];
        BinaryPrimitives.WriteUInt16BigEndian(b, id);
        b[5] = 1; // QDCOUNT
        b[12] = 32;
        b[13] = (byte)('A' + ('*' >> 4));
        b[14] = (byte)('A' + ('*' & 15));
        for (var i = 15; i < 45; i++) b[i] = (byte)'A'; // 15 NUL bytes, each "AA"
        // b[45] = 0: end of name
        b[47] = 0x21; // NBSTAT
        b[49] = 1;    // IN
        return b;
    }

    /// <summary>The machine name (first unique workstation/server name) and MAC of a node status response.</summary>
    public static (string? Name, string? Mac) DecodeNetBiosStatus(ReadOnlySpan<byte> msg)
    {
        try
        {
            if (msg.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(msg[6..]) == 0) return (null, null);
            var pos = 12;
            while (msg[pos] != 0)
            {
                if ((msg[pos] & 0xC0) == 0xC0) { pos++; break; }
                pos += msg[pos] + 1;
            }
            pos++;
            if (BinaryPrimitives.ReadUInt16BigEndian(msg[pos..]) != 0x21) return (null, null);
            pos += 10;
            int count = msg[pos++];
            string? name = null, server = null;
            for (var i = 0; i < count; i++, pos += 18)
            {
                var entry = msg.Slice(pos, 18);
                var group = (entry[16] & 0x80) != 0;
                if (group) continue;
                var text = Encoding.Latin1.GetString(entry[..15]).TrimEnd(' ', '\0');
                if (text.Length == 0) continue;
                if (entry[15] == 0x00) name ??= text;
                else if (entry[15] == 0x20) server ??= text;
            }
            string? mac = null;
            if (pos + 6 <= msg.Length && msg.Slice(pos, 6).ContainsAnyExcept((byte)0)) mac = LanUtil.FormatMac(msg.Slice(pos, 6));
            return (name ?? server, mac);
        }
        catch (ArgumentOutOfRangeException) { return (null, null); }
        catch (IndexOutOfRangeException) { return (null, null); }
    }

    /// <summary>Asks every address for its NetBIOS name table from one socket and collects answers for <paramref name="windowMs"/>.</summary>
    public static async Task<Dictionary<uint, NameInfo>> NetBiosAsync(IReadOnlyCollection<uint> ips, int windowMs, CancellationToken ct)
    {
        Dictionary<uint, NameInfo> result = [];
        if (ips.Count == 0) return result;
        var wanted = ips as IReadOnlySet<uint> ?? ips.ToHashSet();
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Bind(new IPEndPoint(IPAddress.Any, 0));
            var query = EncodeNetBiosQuery(0x5046);
            foreach (var ip in ips)
            {
                try { await s.SendToAsync(query, SocketFlags.None, new IPEndPoint(LanUtil.ToIp(ip), 137), ct).ConfigureAwait(false); }
                catch (SocketException) { }
            }
            await ReceiveAsync(s, windowMs, (src, data) =>
            {
                if (!wanted.Contains(src)) return;
                var (name, mac) = DecodeNetBiosStatus(data.AsSpan());
                if (name is null && mac is null) return;
                result[src] = new NameInfo { Host = name, Mac = mac };
            }, ct).ConfigureAwait(false);
        }
        catch (SocketException) { }
        return result;
    }

    // ---- mDNS ----

    /// <summary>Sends the PTR questions from a socket bound to each local address (so replies come back unicast, RFC 6762 §6.7)
    /// and collects answers for <paramref name="windowMs"/>.</summary>
    public static async Task<Dictionary<uint, NameInfo>> MdnsAsync(IReadOnlyList<uint> localIps, int windowMs, CancellationToken ct)
    {
        Dictionary<uint, NameInfo> result = [];
        var gate = new Lock();
        var query = MdnsWire.EncodeQuery(MdnsQuestions);
        await Task.WhenAll(localIps.Select(async local =>
        {
            try
            {
                using var s = BoundUdp(local);
                await s.SendToAsync(query, SocketFlags.None, MdnsGroup, ct).ConfigureAwait(false);
                await ReceiveAsync(s, windowMs, (src, data) =>
                {
                    var records = MdnsWire.Decode(data.AsSpan());
                    lock (gate) ApplyMdns(result, src, records);
                }, ct).ConfigureAwait(false);
            }
            catch (SocketException) { }
        })).ConfigureAwait(false);
        return result;
    }

    const string ServicesMeta = "_services._dns-sd._udp.local";
    static readonly string[] ModelKeys = ["model", "md", "ty", "am", "usb_MDL"];

    /// <summary>Folds one mDNS response from <paramref name="source"/> into <paramref name="map"/>: service types (PTR),
    /// host names (SRV, A), instance names, and model names from TXT (model=, md=, ty=, am=).</summary>
    public static void ApplyMdns(Dictionary<uint, NameInfo> map, uint source, List<MdnsWire.Record> records)
    {
        if (records.Count == 0) return;
        var info = Get(map, source);
        foreach (var r in records)
        {
            switch (r.Type)
            {
                case MdnsWire.Ptr when r.Target is not null:
                    if (r.Name.Equals(ServicesMeta, StringComparison.OrdinalIgnoreCase)) info.AddService(TrimLocal(r.Target));
                    else if (r.Name.StartsWith('_'))
                    {
                        info.AddService(TrimLocal(r.Name));
                        var cut = r.Target.IndexOf("._", StringComparison.Ordinal);
                        if (cut > 0) info.Friendly ??= r.Target[..cut];
                    }
                    break;
                case MdnsWire.Srv when r.Target is not null:
                    info.Host ??= TrimLocal(r.Target);
                    break;
                case MdnsWire.Txt:
                    foreach (var kv in r.Text)
                    {
                        var eq = kv.IndexOf('=');
                        if (eq <= 0 || eq == kv.Length - 1) continue;
                        var key = kv.AsSpan(0, eq);
                        foreach (var k in ModelKeys)
                            if (key.Equals(k, StringComparison.OrdinalIgnoreCase)) { info.AddService(kv[(eq + 1)..]); break; }
                        if (key.Equals("fn", StringComparison.OrdinalIgnoreCase)) info.Friendly ??= kv[(eq + 1)..];
                    }
                    break;
                case MdnsWire.A:
                    var owner = Get(map, r.Address);
                    if (r.Address == source || owner.Host is null) owner.Host = TrimLocal(r.Name);
                    break;
            }
        }
    }

    static string TrimLocal(string name) => name.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? name[..^6] : name;

    static NameInfo Get(Dictionary<uint, NameInfo> map, uint ip)
    {
        if (!map.TryGetValue(ip, out var info)) map[ip] = info = new NameInfo();
        return info;
    }

    // ---- SSDP ----

    public sealed record SsdpReply(string? Location, string? Server, string? St);

    /// <summary>The LOCATION, SERVER and ST (or NT) headers of an M-SEARCH response or NOTIFY; null when it isn't one.</summary>
    public static SsdpReply? ParseSsdp(string text)
    {
        if (!text.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("NOTIFY", StringComparison.OrdinalIgnoreCase)) return null;
        string? location = null, server = null, st = null;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var colon = raw.IndexOf(':');
            if (colon <= 0) continue;
            var key = raw[..colon].Trim();
            var value = raw[(colon + 1)..].Trim().ToString();
            if (key.Equals("LOCATION", StringComparison.OrdinalIgnoreCase)) location ??= value;
            else if (key.Equals("SERVER", StringComparison.OrdinalIgnoreCase)) server ??= value;
            else if (key.Equals("ST", StringComparison.OrdinalIgnoreCase) || key.Equals("NT", StringComparison.OrdinalIgnoreCase)) st ??= value;
        }
        return new SsdpReply(location, server, st);
    }

    /// <summary>friendlyName, modelName and manufacturer of a UPnP device description.</summary>
    public static (string? Friendly, string? Model, string? Manufacturer) ParseDescription(string xml) =>
        (Tag(xml, "friendlyName"), Tag(xml, "modelName"), Tag(xml, "manufacturer"));

    static string? Tag(string xml, string tag)
    {
        var open = xml.IndexOf("<" + tag + ">", StringComparison.OrdinalIgnoreCase);
        if (open < 0) return null;
        open += tag.Length + 2;
        var close = xml.IndexOf('<', open);
        if (close < 0) return null;
        var value = WebUtility.HtmlDecode(xml[open..close]).Trim();
        return value.Length == 0 ? null : value;
    }

    const int DescriptionCap = 64 * 1024;

    /// <summary>M-SEARCH from each local address, replies for <paramref name="windowMs"/>, then each responder's description
    /// (only from its own address, 1 s, 64 KB).</summary>
    public static async Task<Dictionary<uint, NameInfo>> SsdpAsync(IReadOnlyList<uint> localIps, int windowMs, CancellationToken ct)
    {
        Dictionary<uint, NameInfo> result = [];
        Dictionary<uint, string> locations = [];
        var gate = new Lock();
        await Task.WhenAll(localIps.Select(async local =>
        {
            try
            {
                using var s = BoundUdp(local);
                await s.SendToAsync(MSearch, SocketFlags.None, SsdpGroup, ct).ConfigureAwait(false);
                await ReceiveAsync(s, windowMs, (src, data) =>
                {
                    if (ParseSsdp(Encoding.UTF8.GetString(data.AsSpan())) is not { } reply) return;
                    lock (gate)
                    {
                        var info = Get(result, src);
                        if (reply.St is { } st && st.StartsWith("urn:", StringComparison.OrdinalIgnoreCase)) info.AddService(st);
                        info.AddService(reply.Server);
                        if (reply.Location is { } loc && Uri.TryCreate(loc, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp
                            && uri.Host == LanUtil.Format(src)) // never fetch from an address other than the responder's
                            locations.TryAdd(src, loc);
                    }
                }, ct).ConfigureAwait(false);
            }
            catch (SocketException) { }
        })).ConfigureAwait(false);

        if (locations.Count == 0) return result;
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(1) })
        {
            Timeout = TimeSpan.FromSeconds(1),
            MaxResponseContentBufferSize = DescriptionCap,
        };
        await Task.WhenAll(locations.Select(async kv =>
        {
            string xml;
            try { xml = await http.GetStringAsync(kv.Value, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return; }
            var (friendly, model, manufacturer) = ParseDescription(xml);
            lock (gate)
            {
                var info = result[kv.Key];
                info.Friendly ??= friendly;
                info.Manufacturer ??= manufacturer;
                info.AddService(model);
            }
        })).ConfigureAwait(false);
        return result;
    }

    // ---- UDP plumbing ----

    static Socket BoundUdp(uint local)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            var address = LanUtil.ToIp(local);
            s.Bind(new IPEndPoint(address, 0));
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            return s;
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    /// <summary>Hands every IPv4 datagram that arrives within <paramref name="windowMs"/> to <paramref name="onPacket"/>.</summary>
    static async Task ReceiveAsync(Socket s, int windowMs, Action<uint, ArraySegment<byte>> onPacket, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(9000);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(windowMs);
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (true)
            {
                SocketReceiveFromResult r;
                try { r = await s.ReceiveFromAsync(buffer, SocketFlags.None, any, cts.Token).ConfigureAwait(false); }
                // Windows reports an earlier datagram's ICMP port-unreachable on the next receive; truncation is harmless.
                catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize) { continue; }
                if (r.RemoteEndPoint is IPEndPoint ep && ep.AddressFamily == AddressFamily.InterNetwork)
                    onPacket(LanUtil.ToUInt(ep.Address), new ArraySegment<byte>(buffer, 0, r.ReceivedBytes));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
