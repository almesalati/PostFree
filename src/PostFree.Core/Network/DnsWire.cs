using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PostFree.Core.Network;

/// <summary>A minimal DNS client (RFC 1035) over UDP: query encoding, reply decoding with name compression, and one query.</summary>
internal static class DnsWire
{
    public const ushort A = 1, Ns = 2, Cname = 5, Soa = 6, Ptr = 12, Mx = 15, Txt = 16, Aaaa = 28, Srv = 33, Caa = 257;

    /// <summary>The record types by name ("MX" → 15), for lookups.</summary>
    public static readonly IReadOnlyDictionary<string, ushort> Types = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = A, ["AAAA"] = Aaaa, ["CNAME"] = Cname, ["MX"] = Mx, ["NS"] = Ns, ["TXT"] = Txt, ["SOA"] = Soa, ["SRV"] = Srv, ["CAA"] = Caa, ["PTR"] = Ptr,
    };

    public static string TypeName(ushort type) => Types.FirstOrDefault(t => t.Value == type).Key ?? $"TYPE{type}";

    public sealed record Record(string Name, ushort Type, uint Ttl, string Data);

    public sealed record Response(ushort Id, int Rcode, bool Truncated, IReadOnlyList<Record> Answers);

    /// <summary>A standard query with the RD (recursion desired) flag and one question of class IN.</summary>
    public static byte[] EncodeQuery(ushort id, string name, ushort type)
    {
        var ascii = name.TrimEnd('.');
        if (ascii.Length > 0 && !Ascii.IsValid(ascii)) ascii = new IdnMapping().GetAscii(ascii);
        var labels = ascii.Length == 0 ? [] : ascii.Split('.');
        var size = 12 + 1 + 4;
        foreach (var l in labels)
        {
            if (l.Length is 0 or > 63) throw new ArgumentException($"Invalid DNS name '{name}'.", nameof(name));
            size += 1 + l.Length;
        }
        if (size - 16 > 255) throw new ArgumentException($"DNS name '{name}' is too long.", nameof(name));

        var buf = new byte[size];
        BinaryPrimitives.WriteUInt16BigEndian(buf, id);
        buf[2] = 0x01; // RD
        buf[5] = 1;    // QDCOUNT
        var pos = 12;
        foreach (var l in labels)
        {
            buf[pos++] = (byte)l.Length;
            pos += Encoding.ASCII.GetBytes(l, buf.AsSpan(pos));
        }
        buf[pos++] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos), type);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos + 2), 1); // IN
        return buf;
    }

    /// <summary>Decodes a reply; throws <see cref="FormatException"/> when it is malformed.</summary>
    public static Response Decode(ReadOnlySpan<byte> msg)
    {
        if (msg.Length < 12) throw new FormatException("DNS reply is shorter than its header.");
        var id = BinaryPrimitives.ReadUInt16BigEndian(msg);
        var flags = BinaryPrimitives.ReadUInt16BigEndian(msg[2..]);
        var qd = BinaryPrimitives.ReadUInt16BigEndian(msg[4..]);
        var an = BinaryPrimitives.ReadUInt16BigEndian(msg[6..]);
        var pos = 12;
        for (var i = 0; i < qd; i++)
        {
            ReadName(msg, ref pos);
            pos += 4;
        }
        var answers = new List<Record>(an);
        for (var i = 0; i < an; i++)
        {
            var owner = ReadName(msg, ref pos);
            if (pos + 10 > msg.Length) throw new FormatException("DNS answer is truncated.");
            var type = BinaryPrimitives.ReadUInt16BigEndian(msg[pos..]);
            var ttl = BinaryPrimitives.ReadUInt32BigEndian(msg[(pos + 4)..]);
            var len = BinaryPrimitives.ReadUInt16BigEndian(msg[(pos + 8)..]);
            pos += 10;
            if (pos + len > msg.Length) throw new FormatException("DNS record data is truncated.");
            var data = msg.Slice(pos, len);
            var text = type switch
            {
                A when len == 4 => new IPAddress(data).ToString(),
                Aaaa when len == 16 => new IPAddress(data).ToString(),
                Cname or Ptr or Ns => ReadNameAt(msg, pos),
                Mx when len > 2 => $"{BinaryPrimitives.ReadUInt16BigEndian(data)} {ReadNameAt(msg, pos + 2)}",
                Txt => Strings(data),
                Soa => SoaText(msg, pos),
                Srv when len > 6 => $"{BinaryPrimitives.ReadUInt16BigEndian(data)} {BinaryPrimitives.ReadUInt16BigEndian(data[2..])} {BinaryPrimitives.ReadUInt16BigEndian(data[4..])} {ReadNameAt(msg, pos + 6)}",
                Caa when len > 2 && 2 + data[1] <= len => $"{data[0]} {Encoding.ASCII.GetString(data.Slice(2, data[1]))} \"{Encoding.UTF8.GetString(data[(2 + data[1])..])}\"",
                _ => Convert.ToHexString(data),
            };
            answers.Add(new Record(owner, type, ttl, text));
            pos += len;
        }
        return new Response(id, flags & 0x0F, (flags & 0x0200) != 0, answers);
    }

    static string ReadNameAt(ReadOnlySpan<byte> msg, int pos) => ReadName(msg, ref pos);

    /// <summary>TXT: each character-string quoted, space-separated.</summary>
    static string Strings(ReadOnlySpan<byte> data)
    {
        var parts = new List<string>();
        for (var i = 0; i < data.Length; i += 1 + data[i])
        {
            if (i + 1 + data[i] > data.Length) throw new FormatException("DNS TXT string is truncated.");
            parts.Add($"\"{Encoding.UTF8.GetString(data.Slice(i + 1, data[i]))}\"");
        }
        return string.Join(' ', parts);
    }

    /// <summary>SOA: "primary-ns admin-mailbox serial refresh retry expire minimum".</summary>
    static string SoaText(ReadOnlySpan<byte> msg, int pos)
    {
        var mname = ReadName(msg, ref pos);
        var rname = ReadName(msg, ref pos);
        if (pos + 20 > msg.Length) throw new FormatException("DNS SOA record is truncated.");
        var n = new uint[5];
        for (var i = 0; i < 5; i++) n[i] = BinaryPrimitives.ReadUInt32BigEndian(msg[(pos + 4 * i)..]);
        return $"{mname} {rname} {string.Join(' ', n)}";
    }

    /// <summary>Reads a (possibly compressed) name at <paramref name="pos"/> and moves past it.</summary>
    static string ReadName(ReadOnlySpan<byte> msg, ref int pos)
    {
        var sb = new StringBuilder();
        var p = pos;
        var jumped = false;
        for (var jumps = 0; ; )
        {
            if (p >= msg.Length) throw new FormatException("DNS name runs past the message.");
            int len = msg[p];
            if ((len & 0xC0) == 0xC0)
            {
                if (p + 1 >= msg.Length || ++jumps > 32) throw new FormatException("Bad DNS compression pointer.");
                if (!jumped) pos = p + 2;
                jumped = true;
                p = (len & 0x3F) << 8 | msg[p + 1];
                continue;
            }
            if (len == 0)
            {
                if (!jumped) pos = p + 1;
                return sb.Length == 0 ? "." : sb.ToString();
            }
            if (p + 1 + len > msg.Length) throw new FormatException("DNS label runs past the message.");
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.ASCII.GetString(msg.Slice(p + 1, len)));
            p += 1 + len;
        }
    }

    public static string RcodeText(int rcode) => rcode switch
    {
        0 => "NOERROR",
        1 => "FORMERR (the server rejected the query)",
        2 => "SERVFAIL (the server failed to resolve the name)",
        3 => "NXDOMAIN (the name does not exist)",
        4 => "NOTIMP (query type not supported)",
        5 => "REFUSED (the server refused to answer)",
        _ => $"Error code {rcode}",
    };

    /// <summary>One query over UDP. Returns the reply (null on failure), the time it took and an error text (null when the
    /// reply came back NOERROR). Cancellation of <paramref name="ct"/> throws; the timeout is reported as an error.</summary>
    public static async Task<(Response? Reply, double Milliseconds, string? Error)> QueryAsync(
        IPAddress server, string name, ushort type, int timeoutMs = 2000, CancellationToken ct = default)
    {
        // A truncated (TC) reply is returned as it is; callers that need the whole answer repeat it with QueryTcpAsync.
        var id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1);
        byte[] query;
        try { query = EncodeQuery(id, name, type); }
        catch (ArgumentException e) { return (null, 0, e.Message); }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            using var udp = new UdpClient(server.AddressFamily);
            await udp.SendAsync(query, new IPEndPoint(server, 53), cts.Token).ConfigureAwait(false);
            while (true)
            {
                var received = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (received.Buffer.Length < 2 || BinaryPrimitives.ReadUInt16BigEndian(received.Buffer) != id) continue;
                var ms = NetworkUtil.Ms(start);
                try
                {
                    var reply = Decode(received.Buffer);
                    return (reply, ms, reply.Rcode == 0 ? null : RcodeText(reply.Rcode));
                }
                catch (FormatException e) { return (null, ms, "Malformed reply: " + e.Message); }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, NetworkUtil.Ms(start), "Timed out");
        }
        catch (SocketException e)
        {
            var text = e.SocketErrorCode switch
            {
                SocketError.ConnectionReset or SocketError.ConnectionRefused => "Refused (nothing answers on port 53)",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable => "Unreachable (no route to the server)",
                _ => e.Message,
            };
            return (null, NetworkUtil.Ms(start), text);
        }
    }

    /// <summary>The same query over TCP (2-byte length prefix), for replies too big for UDP.</summary>
    public static async Task<(Response? Reply, double Milliseconds, string? Error)> QueryTcpAsync(
        IPAddress server, string name, ushort type, int timeoutMs = 4000, CancellationToken ct = default)
    {
        var id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1);
        byte[] query;
        try { query = EncodeQuery(id, name, type); }
        catch (ArgumentException e) { return (null, 0, e.Message); }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            using var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(server, 53, cts.Token).ConfigureAwait(false);
            var framed = new byte[query.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)query.Length);
            query.CopyTo(framed, 2);
            await socket.SendAsync(framed, SocketFlags.None, cts.Token).ConfigureAwait(false);
            var length = new byte[2];
            await ReceiveExactlyAsync(socket, length, cts.Token).ConfigureAwait(false);
            var reply = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
            await ReceiveExactlyAsync(socket, reply, cts.Token).ConfigureAwait(false);
            var ms = NetworkUtil.Ms(start);
            try
            {
                var decoded = Decode(reply);
                return (decoded, ms, decoded.Rcode == 0 ? null : RcodeText(decoded.Rcode));
            }
            catch (FormatException e) { return (null, ms, "Malformed reply: " + e.Message); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, NetworkUtil.Ms(start), "Timed out"); }
        catch (SocketException e) { return (null, NetworkUtil.Ms(start), e.Message); }
        catch (EndOfStreamException) { return (null, NetworkUtil.Ms(start), "The server closed the connection."); }
    }

    static async Task ReceiveExactlyAsync(Socket socket, Memory<byte> buffer, CancellationToken ct)
    {
        while (buffer.Length > 0)
        {
            var n = await socket.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            buffer = buffer[n..];
        }
    }
}
