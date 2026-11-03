# Network tools

When a request fails and you can't tell whether the API or the network is to blame, the network tools help you find out. Open them from **Tools > Network**, or type their names in the command palette (`Ctrl+Shift+P`). Each one opens as a document tab next to your requests. Choosing it again switches to the tab that is already open. Network tabs aren't restored when you reopen the workspace.

| Tab | What it shows |
| --- | --- |
| **Network home** | Where the network tools start: status, live traffic, a quick host check and a tile per tool |
| **Network overview** | Every network adapter and its settings |
| **Connectivity & troubleshoot** | A step-by-step diagnosis in plain words, and the connection quality |
| **Devices & map** | The devices on your local network, as a list or a map |
| **VLANs & segments** | The network segments this computer is part of |
| **DNS & route** | DNS record lookup, whois, a DNS speed test, a traceroute and a continuous traceroute (MTR) |
| **Ping & ports** | Ping, a telnet-style TCP connection, a port scan and a TLS certificate check for one host |
| **Host monitor** | Many remote hosts at once: up or down, latency, a port and the certificate, once or continuously |
| **Traffic & connections** | Live throughput of each adapter as charts, and this computer's connections and listeners |

## The Network pane

The sidebar has a **Network** tab next to Collections and Source Control (**View > Panels > Network** shows it too). It keeps the basics in view while you work:

- **Status:** whether this computer is online, its IP address, the adapter it uses and the default gateway. Below them, the current download and upload and a chart of the last two minutes. The public IP shows once **Network overview** or **Connectivity & troubleshoot** has looked it up; the pane itself never contacts an outside service. **Refresh** reads the settings again.
- **Ping a host or IP:** type a host name, an address, `host:port` or a URL and press `Enter` to ping it in **Ping & ports**; the plug button opens a TCP console to it instead. Hosts you check are remembered on the Network home tab.
- **The Network tabs:** one click opens each of the tabs above, or switches to it if it is already open.
- **Devices:** the devices found by the last scan, grouped by kind (routers, computers, phones, printers…) with a count for each. Click a kind to collapse it. Click a device to open **Devices & map** with that device selected. Before the first scan, **Scan the network** opens Devices & map and starts one. The list updates after every scan.

## Network overview

The header shows the computer's name, whether it's online, the active VPN, and the public IP address once you've run a quick check. Each adapter gets a card with:

- its kind, status, and badges for the default route (the adapter internet traffic leaves through), a VPN product, or a VLAN id;
- its addresses, each with a scope badge: Private, Global, Link-local, CGNAT, ULA or APIPA. APIPA (169.254.x.x) is shown in the caution colour: the adapter asked for an address and no DHCP server answered;
- the gateway, DNS servers, DHCP server, MAC, MTU, link speed, Wi-Fi network and signal strength, and traffic counters.

By default the list hides adapters that are down and virtual ones (WSL, Hyper-V, Docker, loopback). Use the two check boxes to show them, and the search box to filter by name, address or MAC. Each value has a copy button, and **Copy all** copies the whole configuration as text. **Refresh** reads the configuration again, and **Auto-refresh** does that every 5 seconds.

**Quick check** tests the adapter, your router, DNS and the internet. Each result appears as soon as its test finishes.

## Connectivity & troubleshoot

Press **Run diagnosis**. Each check appears as it runs, with a mark for passed, warning or failed. Then the result card says in plain words what is most likely wrong, with a numbered list of fixes to try in order. Where a fix is a command, it has a copy button. Last, **Connection quality** shows latency, jitter, packet loss, the public IPv4 and IPv6 addresses, and whether a sign-in page (captive portal) is intercepting web traffic.

**Allow external services** (on by default) lets the check contact outside services: a public IP lookup, a captive-portal probe and public DNS resolvers such as Cloudflare's 1.1.1.1. Turn it off to keep the measurements on this computer, your router and your configured DNS servers. **Copy report** copies everything as text, ready to paste into a support ticket.

## Devices & map

Choose what to scan: **All local subnets** (the networks of your active adapters, without VPNs), one of them, or **Custom range** for subnets such as `192.168.1.0/24` and ranges such as `192.168.1.10-192.168.1.50`, several separated by commas. When the [infrastructure inventory](infrastructure.md) has networks this computer isn't on (other VLANs, other sites), they are listed too, each on its own and all together with the local ones as **Local and inventory networks**; they are scanned through the router, so their devices show without a MAC address and sit on the map in a "routed" segment per /24. Then press **Scan**. The progress bar shows how many addresses have been checked and how many devices have answered so far (`142 / 254 · 23 devices`), and devices appear in the list as they're found. **Stop** ends the scan early.

Addresses that don't answer the first ping get a second, slower one, for phones and smart-home devices that sleep between Wi-Fi beacons, and the ARP cache is read after it: every device on your own subnet has to answer ARP, even when a firewall drops ping. A device that still doesn't show is asleep, on another VLAN or subnet (scan it with **Custom range**), or on a Wi-Fi network that keeps clients apart (guest networks often do).

Each device shows its kind, name, IP address, MAC address, the vendor of its network card, its open ports, its response time, and how it was found (ping, ARP, mDNS, NetBIOS, SSDP or a port probe). Filter by text or by kind, and export the list as CSV or JSON. Select a device to see its details. **Check ports**, or a double-click, checks which common ports it has open.

**Trace route to the internet** (on by default) also traces the route to 1.1.1.1 during a scan, so the map can show the routers between you and the internet.

### The map

Press **Map** to see the network as a diagram: the internet at the top, the route to it, your router, then each segment (subnet or VLAN) as a region with its name and device count, its devices inside.

- **Devices** are coloured by kind (computers and servers blue, phones green, cameras red, TVs and speakers purple, printers amber, network gear teal, smart-home pink, unknown grey), with the name on top and the IP address below. Devices of the same kind sit together. This computer has a double ring.
- **The dot** on a device, router or hop is its response time: green under 20 ms, amber under 150 ms, red slower.
- **The route** is one pill with the number of hops and the last hop's time; hover it to list the hops, click it (or the **Show every hop** button) to see each hop with its time.
- **The legend** above the map lists the kinds found with their counts. Click a kind to show only it, and click it again to show everything. The search box works on the map too: devices it leaves out are dimmed.
- **Links** from the router to a segment are labelled with the adapter or VLAN.

| Action | How |
| --- | --- |
| Zoom | `Ctrl`+mouse wheel, or the zoom buttons |
| Move | Drag, or the mouse wheel (`Shift`+wheel moves sideways) |
| Fit the whole map | The **Fit** button |
| Details | Hover over a node |
| Select | Click a node. The list and the details panel follow; selecting in the list selects on the map and scrolls to it. |
| Check ports | Double-click a device |
| Save as an image | The **Export as PNG** button |

The layout doesn't change between scans: a device that is still there keeps its place, and new devices go into free places in their segment.

## VLANs & segments

One card for each VLAN or untagged segment: the VLAN id (or **Untagged**), its name, interfaces, subnets, number of devices, and how it was found. After a scan in **Devices & map**, open a card to see the devices in it. The cards update after every scan.

PostFree reads VLANs from this computer's own network settings: tagged (802.1Q) interfaces, adapters with a VLAN id, and segments it infers from the addressing. A computer only sees the tags on its own interfaces. On Wi-Fi, the access point adds and removes the VLAN tag of each network name (SSID), and an access switch port does the same for a cable, so those segments show as **Untagged** even when the network is tagged.

To record the VLAN of such a segment, press **Set VLAN** (the tag button) on its card and enter the id. PostFree saves it on the network with that subnet in the [infrastructure inventory](infrastructure.md), creating a network named "VLAN *n*" if there is none, and from then on shows the segment as that VLAN (found by: infrastructure inventory), on this computer and on every computer that syncs the workspace. A network you add or edit in the inventory with a subnet and a VLAN id works the same way. VLANs that exist only on your switches and routers don't show up. To see every VLAN, check the configuration of the switch or router.

## DNS & route

**DNS lookup** shows the records of a name: A and AAAA (addresses), CNAME, MX (mail servers), NS, TXT (SPF, DKIM and verification strings), SOA, SRV and CAA, or **All** of them at once. Enter an IP address to look up its name (PTR). Leave the server empty to ask this computer's DNS server, or enter another one, such as `1.1.1.1` or your router, to compare what each says. An answer too big for UDP is asked again over TCP; the line under the button says which server answered, how fast and over which.

**Whois** shows who a domain or an IP address belongs to. PostFree asks IANA, then the registry and the registrar it points to, and picks out the registrar, creation, update and expiry dates, status, name servers and DNSSEC for a domain, or the network range, name, organisation, country, origin AS and abuse contact for an address. **Full answers** shows every server's reply. A host name such as `www.bbc.co.uk` is looked up as its registered domain (`bbc.co.uk`).

**DNS benchmark** looks up a name (`example.com` by default) on each of your configured DNS servers and, with **Include public resolvers**, on well-known public ones. A bar shows each server's response time, the fastest is highlighted, and your configured servers are marked. Each result also shows the server's answers or its error. If your router's DNS is much slower than a public resolver, set the faster one in your adapter's settings.

**Traceroute** lists every router between you and a host: hop number, address, host name and response time, with a bar for each. Hops appear as they answer. A `*` is a router that didn't answer, which is often normal: many routers don't reply to traceroute probes but still forward traffic.

**Route quality (MTR)** keeps tracing the same host until **Stop**: once a second it probes every hop and adds to its loss, last, average, best and worst time. Loss that starts at one hop and continues to the destination points at that link; loss at a single router that the hops after it don't share is the router limiting its own replies, not a problem.

## Ping & ports

Diagnostics for one remote host. Enter a host name, an address, `host:port` or a URL at the top; a port in it is used by **TCP connect** and **TLS certificate**. **Check all** runs ping, the common-port scan and the TLS check together. In **Devices & map**, **Ping & ports** on a selected device opens this tab with its address.

**Ping** sends ICMP echo requests: set the count (or **Continuous**, until **Stop**), the interval, the payload size and **Don't fragment** (with a large size, this finds the largest packet the path carries). Each reply shows the address that answered, the result, the time and the TTL; above them, the totals: sent, received, loss, minimum, average and maximum time, and jitter. Many hosts and firewalls ignore ping, so no answer doesn't always mean the host is down: try a port.

**TCP connect (telnet)** opens a connection to a port and shows what the service sends, such as an SMTP or SSH banner. Type a line and press `Enter` to send it (with **CR LF** at the end, what SMTP, HTTP and telnet servers expect), for example `HEAD / HTTP/1.0` and an empty line to a web server. Telnet option requests are refused, so telnet servers talk plain text. The status line shows the connect time, or why it failed: refused (the host is up, nothing listens on that port) or no answer (a firewall drops it, or the host is down).

**Port scan** tries a TCP connection to each port: `common` (about 70 well-known ports), or a list and ranges such as `22, 80, 8000-8100`. Open ports are listed with their usual service and connect time as they're found, and a button connects to one in **TCP connect**. The summary counts closed ports (refused: the host is up) and ports with no answer (filtered). Switch to **UDP** to check UDP services: PostFree sends each port a request its usual service answers (DNS, NTP, SNMP with community `public`, NetBIOS, SSDP, mDNS, TFTP, STUN). A reply means open, an ICMP "port unreachable" means closed, and silence means open or filtered, since most UDP services ignore what they don't understand. Only scan hosts you are allowed to.

**TLS certificate** runs a TLS handshake (on port 443 by default) and shows the protocol, cipher suite, negotiated application protocol (ALPN), handshake time, the certificate's subject, issuer, validity dates, names, chain, key type and thumbprint. A pill says whether this computer trusts it and how long it is valid; when it doesn't, the reason is shown: expired, issued for another name, or not chained to a trusted root.

## Network home

The first of the Network tabs, and the quickest way in. The left card shows whether this computer is online, its IP address, adapter, gateway, DNS servers and how many adapters are up; the right card charts all download (filled) and upload of the last two minutes.

**Check a host** takes a host name, an address, `host:port` or a URL. `Enter` or **Ping** pings it; **Connect** opens the TCP console; **Ports** scans its common ports; **TLS** checks its certificate; **Check all** runs ping, ports and TLS together, all in **Ping & ports**. **Monitor** adds it to the **Host monitor** and checks it. The hosts you checked last are listed below the box: click one to use it again. Under that is a tile for every network tool, with what it does.

## Host monitor

Watches many remote hosts side by side. List them one per line or separated by commas: a host name or address (pinged), `host:port` (pinged, and a TCP connection made to the port) or a URL (its port; `https` means 443). On port 443 the certificate is read too. The list is kept between sessions.

**Check now** runs one round: every host at once. **Start monitoring** runs a round every 5, 10, 30 seconds, a minute or 5 minutes until **Stop**. Each host shows its state, its address, the last time (ping, or the TCP connect for hosts that drop ping), the port result, the certificate's remaining days or problem, average, minimum and maximum time and loss over its checks, and a chart of the last 60 checks with a gap where it didn't answer.

| State | Means |
| --- | --- |
| **Up** | It answered and every check passed |
| **Degraded** | It answers, but its port is closed or silent, its certificate is untrusted or ends within 14 days, or it is slower than **Slow over** (300 ms by default; 0 turns it off) |
| **Down** | Neither ping nor its port answered, or the name doesn't resolve |

Every change of state is logged under **Events** with the time and the reason, newest first. The stethoscope button opens a host in **Ping & ports**; the cross removes it from the list.

## Traffic & connections

Live traffic of this computer, read from the operating system once a second while a tab or the Network pane shows it. The top card charts all adapters together over the last two minutes, download filled and upload as a line, with the current rates and the peaks. Below it, a card per adapter: its rates and chart, how much it received and sent since the tab opened, packets per second, the link speed, and its error and discard counters when they aren't zero. **Pause** freezes the charts.

**Connections** lists this computer's TCP connections (local and remote address and port, state) and, with **Listeners**, the TCP and UDP ports it listens on, with counts by state. Type in the filter to narrow it down by address, port, state or protocol; **Refresh** reads the table again. The process behind a connection isn't shown.
