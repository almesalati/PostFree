using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace PostFree.Core.Network;

/// <summary>Subnet math, address scopes and a bounded process runner for the network engine.</summary>
internal static class NetworkUtil
{
    /// <summary>The address with its host bits cleared (works for IPv4 and IPv6).</summary>
    public static IPAddress NetworkAddress(IPAddress address, int prefixLength)
    {
        address = Normalize(address);
        var bytes = address.GetAddressBytes();
        prefixLength = Math.Clamp(prefixLength, 0, bytes.Length * 8);
        for (var i = 0; i < bytes.Length; i++)
        {
            var keep = Math.Clamp(prefixLength - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - keep));
        }
        return new IPAddress(bytes);
    }

    public static IPNetwork Subnet(IPAddress address, int prefixLength)
    {
        var network = NetworkAddress(address, prefixLength);
        return new IPNetwork(network, Math.Clamp(prefixLength, 0, network.GetAddressBytes().Length * 8));
    }

    /// <summary>"192.168.1.0/24" for 192.168.1.37 and 24.</summary>
    public static string Cidr(IPAddress address, int prefixLength) => Subnet(address, prefixLength).ToString();

    public static bool PrefixContains(IPAddress network, int prefixLength, IPAddress address) =>
        Subnet(network, prefixLength).Contains(Normalize(address));

    /// <summary>The usable IPv4 hosts of a subnet (no network or broadcast address for prefixes up to /30), at most <paramref name="max"/>.</summary>
    public static IEnumerable<IPAddress> EnumerateHosts(IPAddress network, int prefixLength, int max = int.MaxValue)
    {
        network = Normalize(network);
        if (network.AddressFamily != AddressFamily.InterNetwork || max <= 0) yield break;
        prefixLength = Math.Clamp(prefixLength, 0, 32);
        var start = ToUInt32(NetworkAddress(network, prefixLength));
        var size = 1UL << (32 - prefixLength);
        ulong first = 0, last = size - 1;
        if (prefixLength <= 30) { first = 1; last = size - 2; }
        var count = 0;
        for (var i = first; i <= last && count < max; i++, count++) yield return FromUInt32((uint)(start + i));
    }

    /// <summary>The scope name of <see cref="IpAddressInfo.Scope"/>.</summary>
    public static string Scope(IPAddress address)
    {
        address = Normalize(address);
        if (IPAddress.IsLoopback(address)) return "Loopback";
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] switch
            {
                10 => "Private",
                169 when b[1] == 254 => "Apipa",
                172 when b[1] is >= 16 and <= 31 => "Private",
                192 when b[1] == 168 => "Private",
                100 when b[1] is >= 64 and <= 127 => "Cgnat",
                _ => "Global",
            };
        }
        if (address.IsIPv6LinkLocal) return "LinkLocal";
        var first = address.GetAddressBytes()[0];
        return (first & 0xFE) == 0xFC ? "Ula" : "Global";
    }

    /// <summary>An address other machines can reach this one at (not loopback, link-local or APIPA).</summary>
    public static bool IsUsable(IpAddressInfo a) => a.Scope is not ("Loopback" or "LinkLocal" or "Apipa");

    static IPAddress Normalize(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    static uint ToUInt32(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    static IPAddress FromUInt32(uint v) => new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);

    /// <summary>Runs a program without a shell and returns its standard output, or null when it is missing, fails to
    /// start or doesn't finish within <paramref name="timeoutMs"/> (it is then killed). Non-Windows runs use <c>LC_ALL=C</c>
    /// so the output is in English.</summary>
    public static async Task<string?> RunProcessAsync(string file, IEnumerable<string> args, int timeoutMs = 2000, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (!OperatingSystem.IsWindows()) psi.Environment["LC_ALL"] = "C";
        // NOTE: output is decoded with the default encoding; non-ASCII Wi-Fi names from netsh on a non-UTF-8 console code
        // page may come out garbled. Upgrade: decode with the OEM code page through CodePagesEncodingProvider.

        Process? process;
        try { process = Process.Start(psi); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or PlatformNotSupportedException) { return null; }
        if (process is null) return null;

        using (process)
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(timeoutMs);
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
                var stderr = process.StandardError.ReadToEndAsync(cts.Token);
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                await stderr.ConfigureAwait(false);
                return await stdout.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { }
                ct.ThrowIfCancellationRequested();
                return null;
            }
        }
    }

    /// <summary>Elapsed milliseconds since <paramref name="startTimestamp"/> (<see cref="Stopwatch.GetTimestamp"/>).</summary>
    public static double Ms(long startTimestamp) => Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
}
