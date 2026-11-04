using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Rdp;

namespace PostFree.Desktop.ViewModels;

/// <summary>Tools → Remote desktop…: the quick-connect form, then <see cref="WorkspaceViewModel.OpenRemoteDesktopAsync"/>.</summary>
public sealed partial class MainViewModel
{
    const string NewTarget = "New connection", SavedPassword = "••••••••";

    static readonly string[] Depths = ["32-bit", "24-bit", "16-bit", "15-bit"];
    static readonly string[] Sounds = ["Play on this computer", "Leave on the remote computer", "Off"];
    static readonly string[] Links = ["Detect automatically", "LAN", "Broadband", "Slow link"];
    static readonly (int W, int H)[] Sizes = [(1920, 1080), (1600, 900), (1366, 768), (1280, 720)];

    static string FitLabel => OperatingSystem.IsWindows() ? "Fit to the tab" : "Fit to the window";

    [RelayCommand]
    async Task RemoteDesktop()
    {
        if (Workspace is not { } ws) return;
        var recent = ws.RecentRdp();
        var start = recent.FirstOrDefault() ?? new RdpSettings();
        var form = new BrokerFormViewModel("Remote desktop", "Connect", OperatingSystem.IsWindows()
            ? "The session opens in a tab. Recent targets and saved passwords stay on this computer, in the workspace's local state."
            : "Opens in the installed Remote Desktop client (Windows App on macOS; FreeRDP or Remmina on Linux).");
        if (recent.Count > 0) form.Add(BrokerField.Choice("Recent", [NewTarget, .. recent.Select(r => r.Name)], start.Name));
        form.Add(BrokerField.Text("Host", "", "server.example.com, 10.0.0.5 or host:3390", mono: true));
        form.Add(BrokerField.Text("User", "", "alice"));
        form.Add(BrokerField.Text("Domain", "", "CORP (optional)"));
        form.Add(BrokerField.Password("Password", "", "Empty: asked when the session starts"));
        form.Add(BrokerField.Check("Save the password", false, "On this computer only (protected by the OS keyring), never in the workspace files"));
        form.Add(BrokerField.Choice("Display", DisplayChoices(recent), DisplayLabel(start)));
        form.Add(BrokerField.Choice("Colours", Depths));
        form.Add(BrokerField.Choice("Sound", Sounds));
        form.Add(BrokerField.Choice("Connection", Links));
        form.Add(BrokerField.Text("RD Gateway", "", "gateway.example.com (empty: none)", mono: true));
        form.Add(BrokerField.Check("Share the clipboard", true));
        form.Add(BrokerField.Check("Share local drives", false));
        form.Add(BrokerField.Check("Share printers", false));
        form.Add(BrokerField.Check("Network Level Authentication (NLA)", true));
        form.Add(BrokerField.Check("Administrative (console) session", false));
        Fill(form, ws, start);

        var filling = false;
        var picked = start.Name;
        form.Changed = f =>
        {
            if (filling || recent.Count == 0 || f.Value("Recent") == picked) return;
            picked = f.Value("Recent");
            filling = true;
            try { Fill(f, ws, recent.FirstOrDefault(r => r.Name == picked) ?? new RdpSettings()); }
            finally { filling = false; }
        };
        form.Validate = f => Read(f).Validate();
        if (await Ui.ShowDialogAsync(form) != true) return;

        var settings = Read(form);
        var typed = form.Value("Password");
        var password = typed == SavedPassword ? ws.RdpPassword(settings) : typed;
        if (form.Checked("Save the password")) { if (typed != SavedPassword) ws.SaveRdpPassword(settings, password); }
        else if (ws.RdpPassword(settings) is not null) ws.SaveRdpPassword(settings, null);
        await ws.OpenRemoteDesktopAsync(settings, string.IsNullOrEmpty(password) ? null : password);
    }

    static void Fill(BrokerFormViewModel f, WorkspaceViewModel ws, RdpSettings s)
    {
        f["Host"].Value = s.Port == RdpSettings.DefaultPort ? s.Host : s.Address;
        f["User"].Value = s.User ?? "";
        f["Domain"].Value = s.Domain ?? "";
        var saved = s.Host.Length > 0 && ws.RdpPassword(s) is not null;
        f["Password"].Value = saved ? SavedPassword : "";
        f["Save the password"].IsChecked = saved;
        f["Display"].Value = DisplayLabel(s);
        f["Colours"].Value = Depths.FirstOrDefault(d => d.StartsWith(s.ColorDepth.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) ?? Depths[0];
        f["Sound"].Value = Sounds[(int)s.Audio];
        f["Connection"].Value = Links[(int)s.Performance];
        f["RD Gateway"].Value = s.Gateway == RdpGateway.None ? "" : s.GatewayHost ?? "";
        f["Share the clipboard"].IsChecked = s.Clipboard;
        f["Share local drives"].IsChecked = s.Drives;
        f["Share printers"].IsChecked = s.Printers;
        f["Network Level Authentication (NLA)"].IsChecked = s.Nla;
        f["Administrative (console) session"].IsChecked = s.Admin;
    }

    static RdpSettings Read(BrokerFormViewModel f)
    {
        static string? N(string s) => s.Trim() is { Length: > 0 } t ? t : null;
        var (host, port) = SplitHost(f.Value("Host").Trim());
        var (display, width, height, multi) = ParseDisplay(f.Value("Display"));
        var gateway = N(f.Value("RD Gateway"));
        return new RdpSettings
        {
            Host = host, Port = port, User = N(f.Value("User")), Domain = N(f.Value("Domain")),
            Display = display, Width = width, Height = height, MultiMonitor = multi,
            ColorDepth = int.Parse(f.Value("Colours")[..2], CultureInfo.InvariantCulture),
            Audio = (RdpAudio)Math.Max(0, Array.IndexOf(Sounds, f.Value("Sound"))),
            Performance = (RdpPerformance)Math.Max(0, Array.IndexOf(Links, f.Value("Connection"))),
            GatewayHost = gateway, Gateway = gateway is null ? RdpGateway.None : RdpGateway.Always,
            Clipboard = f.Checked("Share the clipboard"), Drives = f.Checked("Share local drives"), Printers = f.Checked("Share printers"),
            Nla = f.Checked("Network Level Authentication (NLA)"), Admin = f.Checked("Administrative (console) session"),
        };
    }

    /// <summary>"host", "host:3390", "[fe80::1]:3390" or a bare IPv6 address → host and port.</summary>
    internal static (string Host, int Port) SplitHost(string text)
    {
        if (text.StartsWith('[') && text.IndexOf(']', StringComparison.Ordinal) is var close and > 0)
            return (text[1..close], text[(close + 1)..] is [':', .. var p] && int.TryParse(p, CultureInfo.InvariantCulture, out var port6) ? port6 : RdpSettings.DefaultPort);
        var colon = text.LastIndexOf(':');
        return colon > 0 && colon == text.IndexOf(':', StringComparison.Ordinal) && int.TryParse(text[(colon + 1)..], CultureInfo.InvariantCulture, out var port)
            ? (text[..colon], port)
            : (text, RdpSettings.DefaultPort);
    }

    /// <summary>A Display choice → the display, its size (fixed) and whether it spans every monitor.</summary>
    internal static (RdpDisplay Display, int Width, int Height, bool MultiMonitor) ParseDisplay(string label)
    {
        var (width, height) = label.Split(" × ") is [var w, var h] && int.TryParse(w, CultureInfo.InvariantCulture, out var x) && int.TryParse(h, CultureInfo.InvariantCulture, out var y)
            ? (x, y) : (1920, 1080);
        var display = label == FitLabel ? RdpDisplay.FitToTab : label.StartsWith("Full screen", StringComparison.Ordinal) ? RdpDisplay.FullScreen : RdpDisplay.Fixed;
        return (display, width, height, label == "Full screen, all monitors");
    }

    internal static string DisplayLabel(RdpSettings s) => s.Display switch
    {
        RdpDisplay.FullScreen => s.MultiMonitor ? "Full screen, all monitors" : "Full screen",
        RdpDisplay.Fixed => $"{s.Width} × {s.Height}",
        _ => FitLabel,
    };

    /// <summary>Fit, the common sizes plus any other size a recent target uses, full screen.</summary>
    internal static string[] DisplayChoices(IEnumerable<RdpSettings> recent) =>
        [FitLabel, .. Sizes.Select(z => $"{z.W} × {z.H}").Concat(recent.Where(r => r.Display == RdpDisplay.Fixed).Select(DisplayLabel)).Distinct(), "Full screen", "Full screen, all monitors"];
}
