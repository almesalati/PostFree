namespace PostFree.Core.Rdp;

/// <summary>How the remote desktop is sized: to the tab (resized with it), a fixed resolution (scaled into the tab), or full screen.</summary>
public enum RdpDisplay { FitToTab, Fixed, FullScreen }

/// <summary>Where remote sound plays: here, on the remote computer, or nowhere.</summary>
public enum RdpAudio { Local, Remote, Off }

/// <summary>RD Gateway use: none, always, or only when the host can't be reached directly.</summary>
public enum RdpGateway { None, Always, Detect }

/// <summary>The link the session is tuned for: detected, LAN, broadband, or a slow link (no wallpaper, themes or animations).</summary>
public enum RdpPerformance { Auto, Lan, Broadband, Low }

/// <summary>
/// One remote desktop target and its options. No password: that is passed separately at connect time and stored, if at all,
/// in the workspace's local state (<c>.postfree/</c>). Serialized as-is for the recent targets.
/// </summary>
public sealed record RdpSettings
{
    public const int DefaultPort = 3389;

    public string Host { get; init; } = "";
    public int Port { get; init; } = DefaultPort;
    public string? User { get; init; }
    public string? Domain { get; init; }

    public string? GatewayHost { get; init; }
    public RdpGateway Gateway { get; init; }

    public RdpDisplay Display { get; init; }
    /// <summary>Desktop size for <see cref="RdpDisplay.Fixed"/>.</summary>
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    /// <summary>Span every local monitor (full screen only).</summary>
    public bool MultiMonitor { get; init; }
    /// <summary>Bits per pixel: 15, 16, 24 or 32.</summary>
    public int ColorDepth { get; init; } = 32;

    public bool Clipboard { get; init; } = true;
    public bool Drives { get; init; }
    public bool Printers { get; init; }
    public RdpAudio Audio { get; init; }

    /// <summary>Network Level Authentication (CredSSP) before the session starts.</summary>
    public bool Nla { get; init; } = true;
    /// <summary>The console / administrative session (<c>mstsc /admin</c>).</summary>
    public bool Admin { get; init; }
    public RdpPerformance Performance { get; init; }

    /// <summary>"user@host" (with the port when it isn't 3389): titles and the recent list.</summary>
    public string Name
    {
        get
        {
            var target = Port == DefaultPort ? Host : $"{Host}:{Port}";
            return string.IsNullOrEmpty(User) ? target : $"{User}@{target}";
        }
    }

    /// <summary>"host:port" as RDP clients take it (IPv6 literals bracketed).</summary>
    public string Address => (Host.Contains(':', StringComparison.Ordinal) && !Host.StartsWith('[') ? $"[{Host}]" : Host) + (Port == DefaultPort ? "" : $":{Port}");

    /// <summary>Identity of the target for recents and the saved password: user, domain, host and port, case-insensitive.</summary>
    public string Key => $"{Domain}\\{User}@{Host}:{Port}".ToLowerInvariant();

    /// <summary>TS_PERF_* flags for the session's visual effects (the ActiveX control's PerformanceFlags; the .rdp "disable …" keys).</summary>
    public int PerformanceFlags => Performance switch
    {
        // Wallpaper, full-window drag, menu animations, themes, cursor shadow, cursor blinking.
        RdpPerformance.Low => 0x01 | 0x02 | 0x04 | 0x08 | 0x20 | 0x40,
        RdpPerformance.Broadband => 0x01 | 0x04 | 0x80,
        // Font smoothing and desktop composition: the link can take them, or autodetect turns them down.
        _ => 0x80 | 0x100,
    };

    /// <summary>The .rdp "connection type": 7 autodetect, 6 LAN, 4 high-speed broadband, 1 modem.</summary>
    public int ConnectionType => Performance switch
    {
        RdpPerformance.Lan => 6,
        RdpPerformance.Broadband => 4,
        RdpPerformance.Low => 1,
        _ => 7,
    };

    /// <summary>Null when the target can be connected to, else what to fix.</summary>
    public string? Validate() =>
        string.IsNullOrWhiteSpace(Host) ? "Enter a host name or address."
        : Host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? "The host can't contain spaces."
        : Port is < 1 or > 65535 ? "The port must be between 1 and 65535."
        : Display == RdpDisplay.Fixed && (Width is < 200 or > 8192 || Height is < 200 or > 8192) ? "The size must be between 200 and 8192 pixels each way."
        : ColorDepth is not (15 or 16 or 24 or 32) ? "Colour depth is 15, 16, 24 or 32 bits."
        : null;
}

