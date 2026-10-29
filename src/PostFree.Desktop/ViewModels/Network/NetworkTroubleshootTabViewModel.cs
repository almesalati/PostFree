using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Connectivity and troubleshooting for non-experts: one button runs the troubleshooter (its checks appear one by one), then
/// shows the verdict and fixes, then measures the connection (latency, jitter, loss, public IPs, captive portal).
/// </summary>
public sealed partial class NetworkTroubleshootTabViewModel : NetworkTabViewModel
{
    public const string ExternalHint =
        "When on, the check also asks outside services: a public IP lookup, a captive-portal probe and public DNS resolvers " +
        "(such as Cloudflare 1.1.1.1). When off, only this computer, your router and your configured DNS servers are contacted.";

    public NetworkTroubleshootTabViewModel(WorkspaceViewModel owner) : base(owner, "Troubleshoot") => Diagnose = NewJob();

    public override string Icon => "Stethoscope24";

    public NetworkJob Diagnose { get; }
    public ObservableCollection<CheckRow> Steps { get; } = [];
    public ObservableCollection<FixRow> Fixes { get; } = [];

    [ObservableProperty] public partial bool AllowExternal { get; set; } = true;
    [ObservableProperty] public partial string Phase { get; private set; } = "";
    [ObservableProperty] public partial bool HasRun { get; private set; }
    [ObservableProperty] public partial TroubleshootReport? Report { get; private set; }
    [ObservableProperty] public partial ConnectivityReport? Connectivity { get; private set; }

    public string RunLabel => HasRun ? "Run again" : "Run diagnosis";
    partial void OnHasRunChanged(bool value) => OnPropertyChanged(nameof(RunLabel));

    [RelayCommand]
    Task Run() => Diagnose.RunAsync(async ct =>
    {
        HasRun = true;
        Steps.Clear();
        Fixes.Clear();
        Report = null;
        Connectivity = null;
        Phase = "Checking your network, step by step…";
        var steps = new UiBatch<CheckResult>(batch => { foreach (var r in batch) CheckRow.Upsert(Steps, r); }, ct);
        var report = await Task.Run(() => Troubleshooter.RunAsync(steps, ct), ct);
        steps.Flush();
        Steps.Clear();
        foreach (var s in report.Steps) Steps.Add(new(s));
        for (var i = 0; i < report.Fixes.Count; i++) Fixes.Add(FixRow.Parse(i + 1, report.Fixes[i]));
        Report = report;

        Phase = "Measuring the connection…";
        var external = AllowExternal;
        Connectivity = await Task.Run(() => ConnectivityCheck.RunAsync(new ConnectivityOptions(AllowExternal: external), null, ct), ct);
        Phase = "";
    });

    [RelayCommand]
    Task CopyReport() => Ui.CopyTextAsync(ReportText());

    internal string ReportText()
    {
        var b = new StringBuilder("Network diagnosis").AppendLine();
        foreach (var s in Steps) b.Append("  [").Append(s.Status).Append("] ").Append(s.Title).Append(": ").AppendLine(s.Detail);
        if (Report is { } r)
        {
            b.AppendLine().Append(r.Healthy ? "Healthy. " : "").AppendLine(r.Diagnosis);
            foreach (var f in Fixes) b.Append("  ").Append(f.Number).Append(". ").AppendLine(f.Original);
        }
        if (Connectivity is { } c)
        {
            b.AppendLine().AppendLine(c.Summary);
            b.Append("  Latency ").Append(Network.Ms(c.LatencyMs)).Append(", jitter ").Append(Network.Ms(c.JitterMs))
                .Append(", loss ").AppendLine(c.LossPercent is { } loss ? loss.ToString("0.#", CultureInfo.CurrentCulture) + " %" : "–");
            if (c.PublicIPv4 is { } v4) b.Append("  Public IPv4 ").AppendLine(v4);
            if (c.PublicIPv6 is { } v6) b.Append("  Public IPv6 ").AppendLine(v6);
            if (c.CaptivePortal) b.AppendLine("  A sign-in page (captive portal) intercepts web traffic.");
        }
        return b.ToString();
    }

    // Display values of the connectivity section.
    public string Latency => Network.Ms(Connectivity?.LatencyMs);
    public string Jitter => Network.Ms(Connectivity?.JitterMs);
    public string Loss => Connectivity?.LossPercent is { } l ? l.ToString("0.# '%'", CultureInfo.CurrentCulture) : "–";
    public string PublicIPv4 => Connectivity?.PublicIPv4 ?? "–";
    public string PublicIPv6 => Connectivity?.PublicIPv6 ?? "–";
    public string Captive => Connectivity is null ? "–" : Connectivity.CaptivePortal ? "Sign-in page detected" : "None";

    partial void OnConnectivityChanged(ConnectivityReport? value)
    {
        foreach (var name in (string[])[nameof(Latency), nameof(Jitter), nameof(Loss), nameof(PublicIPv4), nameof(PublicIPv6), nameof(Captive)])
            OnPropertyChanged(name);
    }
}

/// <summary>A numbered fix. A command in backticks ("Flush the cache: `ipconfig /flushdns`") becomes <see cref="Command"/>, copyable.</summary>
// NOTE: assumes the troubleshooter marks commands with backticks; a fix without them is plain text.
public sealed record FixRow(int Number, string Text, string? Command, string Original)
{
    public static FixRow Parse(int number, string fix)
    {
        var start = fix.IndexOf('`');
        var end = start < 0 ? -1 : fix.IndexOf('`', start + 1);
        if (end < 0) return new(number, fix, null, fix);
        var text = (fix[..start] + fix[(end + 1)..]).Trim().TrimEnd(':').Trim();
        return new(number, text, fix[(start + 1)..end], fix);
    }
}
