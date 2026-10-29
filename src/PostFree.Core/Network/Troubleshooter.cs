using System.Net;

namespace PostFree.Core.Network;

/// <summary>A layered diagnosis: link, address, router, DNS, internet, web/captive portal, proxy, VPN, IPv6, MTU, latency.
/// It stops at the first layer that explains the problem and says what to do about it.</summary>
public static class Troubleshooter
{
    const int TimeoutMs = 3000;
    static readonly IPAddress PingTarget = IPAddress.Parse("1.1.1.1");

    public static async Task<TroubleshootReport> RunAsync(IProgress<CheckResult>? progress = null, CancellationToken ct = default)
    {
        var s = await NetworkInfo.SnapshotAsync(ct).ConfigureAwait(false);
        var os = CurrentOs();
        var vpns = NetworkProbes.ActiveVpns(s);
        var vpn = vpns.Count == 0 ? null : string.Join(", ", vpns.Select(v => v.VpnProduct ?? v.Name));
        var host = new ConnectivityOptions().TestHost;
        IReadOnlyList<IPAddress> configured = [.. s.DnsServers.Select(d => IPAddress.TryParse(d, out var ip) ? ip : null).OfType<IPAddress>()];
        var steps = new List<CheckResult>();
        var webFailed = false;

        Func<Task<CheckResult?>>[] layers =
        [
            () => Task.FromResult<CheckResult?>(NetworkProbes.Link(s)),
            () => Task.FromResult<CheckResult?>(NetworkProbes.Address(s)),
            async () => await NetworkProbes.GatewayAsync(s, TimeoutMs, ct).ConfigureAwait(false),
            async () => await NetworkProbes.DnsGroupAsync("dns", "Your DNS servers", configured, host, TimeoutMs, ct).ConfigureAwait(false),
            async () => Status(steps, "dns") == CheckStatus.Pass ? null
                : await NetworkProbes.DnsGroupAsync("dns-public", "Public DNS (1.1.1.1, 8.8.8.8)", NetworkProbes.PublicAnycast, host, TimeoutMs, ct).ConfigureAwait(false),
            async () => (await NetworkProbes.ResolveAsync(host, TimeoutMs, ct).ConfigureAwait(false)).Result,
            async () => await NetworkProbes.TcpAsync(TimeoutMs, ct).ConfigureAwait(false),
            async () =>
            {
                var (r, _) = await NetworkProbes.HttpAsync(TimeoutMs, ct).ConfigureAwait(false);
                webFailed = r is { Id: "http", Status: CheckStatus.Fail };
                return r;
            },
            () => Task.FromResult<CheckResult?>(NetworkProbes.Proxy(s, webFailed)),
            () => Task.FromResult<CheckResult?>(NetworkProbes.Vpn(s)),
            async () => await NetworkProbes.Ipv6Async(s, allowExternal: true, TimeoutMs, ct).ConfigureAwait(false),
            async () => await NetworkProbes.MtuAsync(PingTarget, "1.1.1.1", vpn is not null, TimeoutMs, ct).ConfigureAwait(false),
            async () => (await NetworkProbes.LatencyAsync(PingTarget, "1.1.1.1", 10, TimeoutMs, ct).ConfigureAwait(false)).Result,
        ];

        foreach (var layer in layers)
        {
            if (await layer().ConfigureAwait(false) is not { } step) continue;
            steps.Add(step);
            progress?.Report(step);
            if (Diagnose(steps, os, vpn, finished: false) is { } found) return new TroubleshootReport(steps, found.Diagnosis, found.Fixes, found.Healthy);
        }
        var verdict = Diagnose(steps, os, vpn, finished: true)!;
        return new TroubleshootReport(steps, verdict.Diagnosis, verdict.Fixes, verdict.Healthy);
    }

    internal sealed record Verdict(string Diagnosis, IReadOnlyList<string> Fixes, bool Healthy);

    static CheckStatus? Status(IReadOnlyList<CheckResult> steps, string id) => steps.FirstOrDefault(c => c.Id == id)?.Status;

    internal static string CurrentOs() => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    /// <summary>The decision logic, without any network: the verdict once the steps so far explain the problem, else null
    /// (keep digging). With <paramref name="finished"/> it always returns one, healthy or naming the first minor issue.</summary>
    /// <param name="os">"windows", "macos" or "linux": picks the commands in the fixes.</param>
    /// <param name="vpn">The active VPN's name, or null: adds "disconnect the VPN" where a VPN can be the cause.</param>
    internal static Verdict? Diagnose(IReadOnlyList<CheckResult> steps, string os, string? vpn, bool finished)
    {
        CheckStatus? S(string id) => Status(steps, id);
        string Detail(string id) => steps.First(c => c.Id == id).Detail;
        var f = new Fixes(os);
        string[] Vpn() => vpn is null ? [] : [$"Disconnect {vpn} and try again; if that fixes it, the VPN's DNS or routing is the cause."];

        if (S("link") == CheckStatus.Fail)
            return new("This computer isn't connected to any network.", [f.CheckCable, f.ToggleWifi, f.AirplaneMode], false);
        if (S("address") == CheckStatus.Fail)
            return new("This computer didn't get an IP address from the router (DHCP), so it can't talk to anything: " + Detail("address"),
                [f.Renew, f.ToggleWifi, f.RestartRouter], false);
        if (S("address-duplicate") == CheckStatus.Fail)
            return new("Another device on the network is using this computer's IP address, so traffic goes to the wrong place.",
                [f.Renew, "If the address was set by hand, switch to automatic (DHCP) or pick an unused address.", f.RestartRouter], false);
        if (S("gateway") == CheckStatus.Fail)
            return new("No router (default gateway) is set, so nothing outside the local network can be reached.", [f.Renew, f.RestartRouter], false);

        var dns = S("dns");
        var publicDns = S("dns-public");
        if (dns == CheckStatus.Fail && publicDns == CheckStatus.Pass)
            return new("Your DNS server isn't answering, but the public resolver 1.1.1.1 works: switch DNS servers.",
                [f.ChangeDns, f.FlushDns, .. Vpn(), f.RestartRouter], false);
        if (dns == CheckStatus.Pass && S("dns-resolve") == CheckStatus.Fail)
            return new("Your DNS servers answer, but this computer's own name lookup fails: the DNS cache or the hosts file is stale.",
                [f.FlushDns, f.HostsFile, .. Vpn()], false);

        var tcp = S("tcp");
        if (tcp == CheckStatus.Fail)
            return S("gateway") == CheckStatus.Pass
                ? new("Your router answers, but nothing beyond it does: the internet connection itself is down.",
                    [f.RestartRouter, "Check your internet provider's status page or call them; the line or modem may be down.", .. Vpn()], false)
                : new("Neither your router nor the internet answers.", [f.RestartRouter, f.CheckCable, f.ToggleWifi, .. Vpn()], false);
        if (tcp == CheckStatus.Pass && dns == CheckStatus.Fail && publicDns == CheckStatus.Fail)
            return new("The internet is reachable, but every DNS server fails: something is blocking or breaking DNS (a firewall, security software or the VPN).",
                [.. Vpn(), "Check that the firewall or security software allows DNS (UDP port 53).", f.FlushDns, f.ChangeDns], false);

        if (S("captive") == CheckStatus.Fail)
            return new("This network has a captive portal: it wants you to sign in or accept terms in a browser before it lets traffic out.",
                [f.Captive, "If no sign-in page appears, forget the network and join it again."], false);
        if (S("http") == CheckStatus.Fail)
        {
            var proxy = S("proxy");
            if (proxy == CheckStatus.Fail)
                return new("Web requests fail through the configured proxy: the proxy is down or set wrong.", [f.ProxySettings, .. Vpn()], false);
            if (proxy is not null || finished)
                return new("Connections work, but web requests are blocked: a firewall, security software or a filtering network is in the way.",
                    ["Pause the firewall or security software briefly to see whether it's the cause.", .. Vpn(), "Try another network (a phone hotspot) to compare."], false);
            return null;
        }

        if (!finished) return null;

        if (S("ipv6") == CheckStatus.Warn)
            return new("IPv6 is broken while IPv4 works, so some apps and sites stall before falling back to IPv4.",
                [f.RestartRouter, f.DisableIpv6, "Ask your internet provider about IPv6 if it keeps happening."], false);
        if (S("mtu") == CheckStatus.Warn)
            return new("Large packets don't get through unfragmented (" + Detail("mtu").TrimEnd('.') + "), which can stall downloads, VPNs and some sites.",
                [f.SetMtu, .. Vpn()], false);
        if (S("latency") == CheckStatus.Warn)
            return new("The connection works but is slow or unstable: " + Detail("latency"),
                ["Move closer to the router or use a network cable.", "Pause large downloads, uploads and streams on this network.", f.RestartRouter, .. Vpn()], false);
        return new("Everything checks out: the connection, address, router, DNS and internet all work.", [], true);
    }

    /// <summary>Concrete steps for one OS.</summary>
    sealed class Fixes(string os)
    {
        string Pick(string windows, string macos, string linux) => os switch { "windows" => windows, "macos" => macos, _ => linux };

        public string CheckCable => "Check that the network cable is plugged in firmly at both ends (the port light should be on).";
        public string ToggleWifi => Pick("Turn Wi-Fi off and on again (Settings > Network & internet > Wi-Fi), or rejoin the network.",
            "Turn Wi-Fi off and on again from the menu bar, or rejoin the network.",
            "Turn Wi-Fi off and on again: run `nmcli radio wifi off && nmcli radio wifi on`.");
        public string AirplaneMode => "Make sure airplane mode is off.";
        public string RestartRouter => "Restart the router and modem: unplug them for 30 seconds, plug them back in and wait two minutes.";
        public string Renew => Pick("Renew the address: run `ipconfig /release` and then `ipconfig /renew` in a terminal.",
            "Renew the address: run `sudo ipconfig set en0 DHCP` (en0 is usually Wi-Fi), or turn Wi-Fi off and on.",
            "Renew the address: run `nmcli networking off && nmcli networking on` (or `sudo dhclient -r && sudo dhclient`).");
        public string FlushDns => Pick("Flush the DNS cache: run `ipconfig /flushdns`.",
            "Flush the DNS cache: run `sudo dscacheutil -flushcache; sudo killall -HUP mDNSResponder`.",
            "Flush the DNS cache: run `resolvectl flush-caches`.");
        public string ChangeDns => Pick("Set DNS to 1.1.1.1 and 8.8.8.8: Settings > Network & internet > your adapter > DNS server assignment > Edit.",
            "Set DNS to 1.1.1.1 and 8.8.8.8: System Settings > Network > your network > Details > DNS.",
            "Set DNS to 1.1.1.1 and 8.8.8.8: `nmcli connection modify <name> ipv4.dns \"1.1.1.1 8.8.8.8\" ipv4.ignore-auto-dns yes`, then reconnect.");
        public string HostsFile => Pick(@"Check C:\Windows\System32\drivers\etc\hosts for stale entries.",
            "Check /etc/hosts for stale entries.", "Check /etc/hosts and /etc/nsswitch.conf for stale entries.");
        public string Captive => "Open a browser and go to http://neverssl.com to bring up the sign-in page, then log in or accept the terms.";
        public string ProxySettings => Pick("Check the proxy: Settings > Network & internet > Proxy (turn off \"Use a proxy server\" if you don't need one).",
            "Check the proxy: System Settings > Network > your network > Details > Proxies.",
            "Check the proxy: the http_proxy/https_proxy environment variables and Settings > Network > Network Proxy.");
        public string DisableIpv6 => Pick("Turn off IPv6 on the adapter: run `Disable-NetAdapterBinding -Name \"Wi-Fi\" -ComponentID ms_tcpip6` in an administrator PowerShell.",
            "Turn off IPv6: run `networksetup -setv6off Wi-Fi`.",
            "Turn off IPv6 on the connection: run `nmcli connection modify <name> ipv6.method disabled`, then reconnect.");
        public string SetMtu => Pick("Lower the MTU: run `netsh interface ipv4 set subinterface \"Wi-Fi\" mtu=1400 store=persistent` as administrator.",
            "Lower the MTU: run `sudo networksetup -setMTU en0 1400`.",
            "Lower the MTU: run `sudo ip link set dev <interface> mtu 1400`.");
    }
}
