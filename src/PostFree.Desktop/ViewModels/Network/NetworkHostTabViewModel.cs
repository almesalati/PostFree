using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Sockets;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Ping &amp; ports: diagnostics for one remote host. Ping with live replies and statistics (or continuous), a telnet-style TCP
/// console, a port scan and a TLS certificate check. The host accepts "name", "name:port" and URLs; a port there wins.
/// </summary>
public sealed partial class NetworkHostTabViewModel : NetworkTabViewModel
{
    const int MaxPingRows = 200, MaxOutputChars = 256 * 1024;
    readonly List<PingSample> _samples = [];
    TcpConsole? _console;
    CancellationTokenSource? _consoleCts;

    public NetworkHostTabViewModel(WorkspaceViewModel owner) : base(owner, "Ping & ports")
    {
        PingJob = NewJob();
        ConnectJob = NewJob();
        ScanJob = NewJob();
        TlsJob = NewJob();
    }

    public override string Icon => "PlugConnected24";

    public NetworkJob PingJob { get; }
    public NetworkJob ConnectJob { get; }
    public NetworkJob ScanJob { get; }
    public NetworkJob TlsJob { get; }

    [ObservableProperty] public partial string Host { get; set; } = "example.com";

    /// <summary>Ping, open ports and TLS together.</summary>
    [RelayCommand]
    Task CheckAll() => Task.WhenAll(Ping(), Scan(), Tls());

    // ---- ping ----

    [ObservableProperty] public partial int Count { get; set; } = 4;
    [ObservableProperty] public partial bool Continuous { get; set; }
    [ObservableProperty] public partial int IntervalMs { get; set; } = 1000;
    [ObservableProperty] public partial int Size { get; set; } = 32;
    [ObservableProperty] public partial bool DontFragment { get; set; }
    /// <summary>The latest replies (at most 200); the statistics cover all of them.</summary>
    public ObservableCollection<PingRow> PingRows { get; } = [];
    [ObservableProperty] public partial string PingStats { get; private set; } = "";

    [RelayCommand]
    Task Ping() => PingJob.RunAsync(async ct =>
    {
        _samples.Clear();
        PingRows.Clear();
        PingStats = "";
        var (host, _) = HostTools.ParseTarget(Host);
        var (count, interval, size, df) = (Continuous ? 0 : Math.Max(1, Count), IntervalMs, Size, DontFragment);
        var progress = new UiBatch<PingSample>(AddReplies, ct);
        await Task.Run(() => HostTools.PingAsync(host, count, interval, size, df, progress: progress, ct: ct), ct);
        progress.Flush();
    });

    void AddReplies(List<PingSample> batch)
    {
        _samples.AddRange(batch);
        foreach (var s in batch) PingRows.Add(new(s));
        while (PingRows.Count > MaxPingRows) PingRows.RemoveAt(0);
        var st = PingSummary.Of(_samples);
        var loss = st.LossPercent.ToString("0.#", CultureInfo.CurrentCulture);
        PingStats = st.Received == 0
            ? $"Sent {st.Sent}, received 0 ({loss}% loss)"
            : $"Sent {st.Sent}, received {st.Received} ({loss}% loss) · min {Network.Ms(st.MinMs)} · avg {Network.Ms(st.AvgMs)} · max {Network.Ms(st.MaxMs)} · jitter {Network.Ms(st.JitterMs)}";
    }

    // ---- TCP console ----

    [ObservableProperty] public partial int Port { get; set; } = 80;
    [ObservableProperty] public partial bool IsConnected { get; private set; }
    [ObservableProperty] public partial string ConnectStatus { get; private set; } = "";
    /// <summary>What the server sent (and the lines typed, after "> "), the last 256 K characters.</summary>
    [ObservableProperty] public partial string Output { get; private set; } = "";
    [ObservableProperty] public partial string Input { get; set; } = "";
    /// <summary>End each line sent with CR LF (what SMTP, HTTP and telnet expect).</summary>
    [ObservableProperty] public partial bool SendNewline { get; set; } = true;

    [RelayCommand]
    Task Connect() => ConnectJob.RunAsync(async ct =>
    {
        await DisconnectAsync();
        Output = "";
        var (host, port) = HostTools.ParseTarget(Host);
        port ??= Port;
        ConnectStatus = $"Connecting to {host}:{port}…";
        var session = _consoleCts = new CancellationTokenSource();
        var received = new UiBatch<string>(Append, session.Token);
        TcpConsole console;
        try { console = await Task.Run(() => TcpConsole.ConnectAsync(host, port.Value, received, ct: ct), ct); }
        catch
        {
            ConnectStatus = "";
            throw;
        }
        _console = console;
        IsConnected = true;
        ConnectStatus = $"Connected to {console.Remote} in {Network.Ms(console.ConnectMs)} (from {console.Local}).";
        _ = WatchAsync(console, received);
    });

    /// <summary>The server closed it (or the connection broke): show the last of what it sent, then say why.</summary>
    async Task WatchAsync(TcpConsole console, UiBatch<string> received)
    {
        var why = await console.Completion;
        if (_console != console) return;
        received.Flush();
        _console = null;
        IsConnected = false;
        ConnectStatus = why;
        await console.DisposeAsync();
    }

    [RelayCommand]
    async Task Send()
    {
        if (_console is not { } console) return;
        var line = Input;
        Input = "";
        Append([$"> {line}\n"]);
        try { await console.SendAsync(SendNewline ? line + "\r\n" : line); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { ConnectStatus = "Sending failed: " + e.Message; }
    }

    [RelayCommand]
    Task Disconnect() => DisconnectAsync();

    async Task DisconnectAsync()
    {
        _consoleCts?.Cancel();
        _consoleCts = null;
        if (_console is not { } console) return;
        _console = null;
        IsConnected = false;
        ConnectStatus = "Disconnected.";
        await console.DisposeAsync();
    }

    void Append(List<string> chunks)
    {
        var text = string.Concat(chunks).Replace("\r\n", "\n", StringComparison.Ordinal);
        var output = Output + text;
        Output = output.Length > MaxOutputChars ? output[^MaxOutputChars..] : output;
    }

    // ---- port scan ----

    /// <summary>"common", or ports and ranges: "22, 80, 8000-8100".</summary>
    [ObservableProperty] public partial string Ports { get; set; } = "common";
    public IReadOnlyList<string> Protocols { get; } = ["TCP", "UDP"];
    [ObservableProperty] public partial string Protocol { get; set; } = "TCP";
    public ObservableCollection<PortRow> OpenPorts { get; } = [];
    [ObservableProperty] public partial string ScanSummary { get; private set; } = "";

    [RelayCommand]
    Task Scan() => ScanJob.RunAsync(async ct =>
    {
        OpenPorts.Clear();
        ScanSummary = "";
        var (host, _) = HostTools.ParseTarget(Host);
        var udp = Protocol == "UDP";
        var ports = HostTools.ParsePorts(Ports, udp);
        int done = 0, closed = 0, silent = 0;
        var progress = new UiBatch<PortProbe>(batch =>
        {
            foreach (var p in batch)
            {
                done++;
                if (p.State == PortState.Open)
                {
                    var i = 0;
                    while (i < OpenPorts.Count && OpenPorts[i].Port < p.Port) i++;
                    OpenPorts.Insert(i, new(p, !udp));
                }
                else if (p.State == PortState.Closed) closed++;
                else silent++;
            }
            ScanSummary = $"Checked {done} of {ports.Count} ports…";
        }, ct);
        await Task.Run(() => udp
            ? HostTools.ScanUdpAsync(host, ports, progress: progress, ct: ct)
            : HostTools.ScanAsync(host, ports, parallel: 128, progress: progress, ct: ct), ct);
        progress.Flush();
        ScanSummary = $"{WorkspaceHomeViewModel.Plural(OpenPorts.Count, udp ? "answering UDP port" : "open port")} of {ports.Count} · {closed} closed · " +
            (udp ? $"{silent} no answer (open or filtered)" : $"{silent} no answer (filtered)");
    });

    /// <summary>An open port of the scan, in the TCP console.</summary>
    [RelayCommand]
    Task ConnectTo(PortRow? row)
    {
        if (row is null) return Task.CompletedTask;
        Port = row.Port;
        Host = HostTools.ParseTarget(Host).Host;
        return Connect();
    }

    // ---- TLS ----

    [ObservableProperty] public partial int TlsPort { get; set; } = 443;
    public ObservableCollection<NetworkField> TlsFields { get; } = [];
    /// <summary>"Valid, expires in 54 days" or "Not trusted"; <see cref="TlsProblem"/> says why.</summary>
    [ObservableProperty] public partial string TlsVerdict { get; private set; } = "";
    [ObservableProperty] public partial bool TlsTrusted { get; private set; }
    [ObservableProperty] public partial string? TlsProblem { get; private set; }

    [RelayCommand]
    Task Tls() => TlsJob.RunAsync(async ct =>
    {
        TlsFields.Clear();
        (TlsVerdict, TlsProblem, TlsTrusted) = ("", null, false);
        var (host, port) = HostTools.ParseTarget(Host);
        var r = await Task.Run(() => HostTools.TlsAsync(host, port ?? TlsPort, ct: ct), ct);
        var days = (int)Math.Floor((r.NotAfter - DateTimeOffset.Now).TotalDays);
        TlsTrusted = r.Problem is null;
        TlsProblem = r.Problem;
        TlsVerdict = !TlsTrusted ? "Not trusted" : days < 14 ? $"Valid, expires in {WorkspaceHomeViewModel.Plural(days, "day")}" : $"Valid for {WorkspaceHomeViewModel.Plural(days, "more day")}";
        void Add(string label, string? value) { if (!string.IsNullOrEmpty(value)) TlsFields.Add(new(label, value)); }
        Add("Address", r.Address);
        Add("Protocol", r.Protocol);
        Add("Cipher suite", r.Cipher);
        Add("ALPN", r.Alpn);
        Add("Handshake", Network.Ms(r.HandshakeMs));
        Add("Subject", r.Subject);
        Add("Issuer", r.Issuer);
        Add("Valid from", r.NotBefore.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture));
        Add("Valid until", r.NotAfter.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture));
        Add("Names", string.Join(", ", r.Names));
        Add("Chain", string.Join(" → ", r.Chain));
        Add("Key", r.KeyAlgorithm);
        Add("SHA-1 thumbprint", r.Thumbprint);
    });

    public override void OnClosed()
    {
        _ = DisconnectAsync();
        base.OnClosed();
    }
}

public sealed record PingRow(PingSample Model)
{
    public string Sequence => Model.Sequence.ToString(CultureInfo.CurrentCulture);
    public string From => Model.From ?? "–";
    public string Status => Model.Status;
    public bool Ok => Model.Ms is not null;
    public string Time => Network.Ms(Model.Ms);
    public string Ttl => Model.Ttl?.ToString(CultureInfo.CurrentCulture) ?? "";
}

public sealed record PortRow(PortProbe Model, bool IsTcp = true)
{
    public int Port => Model.Port;
    public string PortText => Model.Port.ToString(CultureInfo.InvariantCulture);
    public string Service => Model.Service ?? "";
    public string Time => Network.Ms(Model.Ms);
}
