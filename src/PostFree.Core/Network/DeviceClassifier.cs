namespace PostFree.Core.Network;

/// <summary>Guesses what a LAN device is from its host name, announced services, open ports and NIC vendor.</summary>
// NOTE: an ordered rule table of substrings and port sets, first match wins (host name, then strong service hints, then ports,
// then vendor, then weak hints). Good enough for icons on a map; upgrade path: score every rule and keep the best total.
public static class DeviceClassifier
{
    static readonly (string[] Patterns, DeviceKind Kind)[] HostRules =
    [
        (["ipad", "tablet", "kindle", "galaxy-tab", "galaxytab"], DeviceKind.Tablet),
        (["iphone", "android", "galaxy", "pixel", "oneplus", "redmi"], DeviceKind.Phone),
        (["macbook", "imac", "macmini", "mac-mini", "desktop-", "laptop", "notebook", "thinkpad", "-pc"], DeviceKind.Computer),
        (["printer", "epson", "hp-", "brn", "brw", "canon", "laserjet", "officejet", "deskjet"], DeviceKind.Printer),
        (["ipcam", "camera", "cam"], DeviceKind.Camera),
        (["chromecast", "roku", "appletv", "apple-tv", "firetv", "bravia", "tv"], DeviceKind.Tv),
        (["sonos", "echo", "homepod", "google-home", "nest-audio", "nest-mini"], DeviceKind.Speaker),
        (["diskstation", "synology", "qnap", "readynas", "nas"], DeviceKind.Nas),
        (["xbox", "playstation", "ps4", "ps5", "nintendo"], DeviceKind.GameConsole),
        (["raspberry"], DeviceKind.Server),
        (["esp_", "esp-", "esp32", "esp8266", "tasmota", "shelly", "sonoff", "tuya", "wled"], DeviceKind.Iot),
    ];

    // Matched against mDNS service types, TXT model names, SSDP device types and SERVER strings (lower-cased).
    static readonly (string[] Patterns, DeviceKind Kind)[] StrongServiceRules =
    [
        (["audioaccessory", "homepod", "sonos", "zoneplayer", "google home", "nest mini", "nest audio", "home mini"], DeviceKind.Speaker),
        (["appletv", "_googlecast", "roku", "dial-multiscreen", "_androidtvremote"], DeviceKind.Tv),
        (["ipad"], DeviceKind.Tablet),
        (["iphone"], DeviceKind.Phone),
        (["macbook", "imac", "macmini", "macpro", "mac1"], DeviceKind.Computer),
        (["_ipp", "_printer", "_pdl-datastream", "device:printer", "_uscan", "_scanner"], DeviceKind.Printer),
        (["synology", "qnap", "diskstation", "_adisk"], DeviceKind.Nas),
        (["internetgatewaydevice", "wanipconnection"], DeviceKind.NetworkGear),
        (["networkvideotransmitter", "_rtsp", "ipcamera"], DeviceKind.Camera),
        (["_airplay"], DeviceKind.Tv),
        (["_raop", "_spotify-connect"], DeviceKind.Speaker),
        (["_hap", "_hue", "_matter", "_mqtt"], DeviceKind.Iot),
    ];

    static readonly (string[] Patterns, DeviceKind Kind)[] WeakServiceRules =
    [
        (["_smb", "_afpovertcp", "_workstation", "_rfb", "_ssh", "_sftp"], DeviceKind.Computer),
        (["mediarenderer"], DeviceKind.Tv),
    ];

    static readonly (string[] Patterns, DeviceKind Kind)[] VendorRules =
    [
        (["espressif", "tuya", "signify", "belkin", "lifx", "meross", "netatmo", "irobot", "ecobee", "nest labs", "smartthings", "withings"], DeviceKind.Iot),
        (["hikvision", "dahua", "axis", "reolink", "wyze"], DeviceKind.Camera),
        (["sonos", "bose"], DeviceKind.Speaker),
        (["nintendo", "sony interactive"], DeviceKind.GameConsole),
        (["roku", "lg electronics", "sony", "tivo", "panasonic"], DeviceKind.Tv),
        (["synology", "qnap", "western digital"], DeviceKind.Nas),
        (["brother", "canon", "epson", "lexmark", "kyocera", "ricoh", "xerox", "zebra"], DeviceKind.Printer),
        (["cisco", "ubiquiti", "netgear", "tp-link", "mikrotik", "aruba", "juniper", "ruckus", "fortinet", "d-link", "zyxel", "avm",
          "linksys", "palo alto", "zte", "tenda", "arris"], DeviceKind.NetworkGear),
        (["raspberry", "supermicro", "vmware"], DeviceKind.Server),
        (["grandstream", "polycom", "yealink", "oneplus", "motorola", "xiaomi"], DeviceKind.Phone),
        (["intel", "dell", "lenovo", "gigabyte", "micro-star", "asrock", "hon hai", "realtek", "azurewave", "fujitsu", "toshiba",
          "microsoft", "virtualbox"], DeviceKind.Computer),
        (["amazon"], DeviceKind.Speaker), // Echo is the most common Amazon device on a home LAN
    ];

    static readonly string[] NetworkGearVendors = ["cisco", "ubiquiti", "netgear", "tp-link", "mikrotik", "aruba", "juniper", "d-link", "zyxel"];

    /// <summary>The device's kind: <see cref="DeviceKind.ThisComputer"/> for this machine, <see cref="DeviceKind.Router"/> for a
    /// gateway, else the first rule that matches.</summary>
    public static DeviceKind Classify(LanDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.IsSelf) return DeviceKind.ThisComputer;
        if (device.IsGateway) return DeviceKind.Router;

        var host = device.HostName?.ToLowerInvariant() ?? "";
        var vendor = device.Vendor?.ToLowerInvariant() ?? "";
        var services = device.Services.Count == 0 ? "" : string.Join('\n', device.Services).ToLowerInvariant();

        if (host.Length > 0)
        {
            if (Match(host, HostRules) is { } byHost) return byHost;
            // "switch" is a Nintendo Switch unless the NIC is from a network-gear maker.
            if (host.Contains("switch", StringComparison.Ordinal) && !NetworkGearVendors.Any(vendor.Contains)) return DeviceKind.GameConsole;
        }
        if (Match(services, StrongServiceRules) is { } byService) return byService;
        if (ByPorts(device.OpenPorts) is { } byPorts) return byPorts;
        if (vendor.Length > 0 && Match(vendor, VendorRules) is { } byVendor) return byVendor;
        if (Match(services, WeakServiceRules) is { } weak) return weak;
        if (Has(device.OpenPorts, 445) || Has(device.OpenPorts, 139) || Has(device.OpenPorts, 548)) return DeviceKind.Computer;
        if (Has(device.OpenPorts, 22)) return DeviceKind.Server;
        return DeviceKind.Unknown;
    }

    static DeviceKind? ByPorts(IReadOnlyList<int> p)
    {
        if (p.Count == 0) return null;
        if (Has(p, 9100) || Has(p, 515) || Has(p, 631)) return DeviceKind.Printer;
        if (Has(p, 62078)) return DeviceKind.Phone;
        if (Has(p, 554)) return DeviceKind.Camera;
        if (Has(p, 8008) || Has(p, 8009)) return DeviceKind.Tv;
        if (Has(p, 445) && Has(p, 5000)) return DeviceKind.Nas;
        if (Has(p, 3389)) return DeviceKind.Computer;
        if (Has(p, 1883)) return DeviceKind.Iot;
        if (Has(p, 53) && Has(p, 80)) return DeviceKind.NetworkGear; // a second router or access point
        return null;
    }

    static bool Has(IReadOnlyList<int> ports, int port)
    {
        foreach (var p in ports) if (p == port) return true;
        return false;
    }

    static DeviceKind? Match(string text, (string[] Patterns, DeviceKind Kind)[] rules)
    {
        if (text.Length == 0) return null;
        foreach (var (patterns, kind) in rules)
            foreach (var p in patterns)
                if (text.Contains(p, StringComparison.Ordinal)) return kind;
        return null;
    }
}
