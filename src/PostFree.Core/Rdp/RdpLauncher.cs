using System.Diagnostics;
using System.Globalization;

namespace PostFree.Core.Rdp;

/// <summary>The external Remote Desktop clients used off Windows.</summary>
public enum RdpClient
{
    /// <summary>macOS: Windows App (formerly Microsoft Remote Desktop), opened on a .rdp file.</summary>
    MacApp,
    /// <summary>FreeRDP 3 (<c>xfreerdp3</c>, or <c>xfreerdp</c> reporting version 3).</summary>
    FreeRdp3,
    FreeRdp2,
    /// <summary>Remmina, opened on a .rdp file.</summary>
    Remmina,
}

/// <summary>A client process to start: <see cref="Input"/> is written to its standard input (the password), never on the command line.</summary>
public sealed record RdpLaunch(string FileName, IReadOnlyList<string> Arguments, string? Input);

/// <summary>
/// Opens a target in the platform's Remote Desktop client when it can't be embedded (macOS, Linux): finds the client, builds its
/// command line, and starts it. FreeRDP gets the password on standard input (<c>/from-stdin</c>); Windows App and Remmina get a
/// .rdp file (no password: they ask).
/// </summary>
public static class RdpLauncher
{
    public static readonly string[] MacApps = ["Windows App", "Microsoft Remote Desktop"];

    /// <summary>Shown when no client is installed.</summary>
    public static string MissingClientMessage => OperatingSystem.IsMacOS()
        ? "No Remote Desktop client found. Install Windows App (formerly Microsoft Remote Desktop) from the App Store, then try again."
        : "No Remote Desktop client found. Install FreeRDP (xfreerdp3 or xfreerdp, e.g. the freerdp3-x11 package) or Remmina with its RDP plugin, then try again.";

    /// <summary>The installed client and its executable (the app name on macOS), or null. May start a process (FreeRDP's version): keep off the UI thread.</summary>
    public static (RdpClient Client, string Path)? Find()
    {
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var app in MacApps)
                if (Directory.Exists($"/Applications/{app}.app") || Directory.Exists(Path.Combine(home, "Applications", app + ".app")))
                    return (RdpClient.MacApp, app);
            return null;
        }
        if (OnPath("xfreerdp3") is { } v3) return (RdpClient.FreeRdp3, v3);
        if (OnPath("xfreerdp") is { } any) return (IsFreeRdp3(any) ? RdpClient.FreeRdp3 : RdpClient.FreeRdp2, any);
        if (OnPath("remmina") is { } remmina) return (RdpClient.Remmina, remmina);
        return null;
    }

    /// <summary>The command for <paramref name="client"/>; <paramref name="rdpFile"/> is the written .rdp file for the clients that open one.</summary>
    public static RdpLaunch Plan(RdpClient client, string path, RdpSettings s, string? password, string? rdpFile)
    {
        if (client == RdpClient.MacApp) return new("open", ["-a", path, rdpFile!], null);
        if (client == RdpClient.Remmina) return new(path, ["-c", rdpFile!], null);

        var v3 = client == RdpClient.FreeRdp3;
        List<string> args = [$"/v:{s.Address}"];
        if (!string.IsNullOrEmpty(s.User)) args.Add($"/u:{s.User}");
        if (!string.IsNullOrEmpty(s.Domain)) args.Add($"/d:{s.Domain}");
        args.Add($"/t:{s.Name}");
        switch (s.Display)
        {
            case RdpDisplay.Fixed:
                args.Add(string.Create(CultureInfo.InvariantCulture, $"/size:{s.Width}x{s.Height}"));
                args.Add("/smart-sizing");
                break;
            case RdpDisplay.FullScreen:
                args.Add("/f");
                if (s.MultiMonitor) args.Add("/multimon");
                break;
            default:
                args.Add("/dynamic-resolution");
                break;
        }
        args.Add(string.Create(CultureInfo.InvariantCulture, $"/bpp:{s.ColorDepth}"));
        args.Add(s.Clipboard ? "+clipboard" : "-clipboard");
        if (s.Drives) args.Add("+home-drive");
        if (s.Printers) args.Add("/printer");
        args.Add(s.Audio switch { RdpAudio.Remote => "/audio-mode:1", RdpAudio.Off => "/audio-mode:2", _ => "/sound" });
        if (!s.Nla) args.Add("/sec:tls");
        if (s.Admin) args.Add("/admin");
        args.Add("/network:" + s.Performance switch { RdpPerformance.Lan => "lan", RdpPerformance.Broadband => "broadband-high", RdpPerformance.Low => "modem", _ => "auto" });
        if (s.Gateway != RdpGateway.None && !string.IsNullOrWhiteSpace(s.GatewayHost))
        {
            var method = s.Gateway == RdpGateway.Always ? "direct" : "detect";
            if (v3) args.Add($"/gateway:g:{s.GatewayHost},usage-method:{method}");
            else args.AddRange([$"/g:{s.GatewayHost}", $"/gateway-usage-method:{method}"]);
        }
        args.Add(v3 ? "/cert:tofu" : "/cert-tofu"); // trust on first use, warn when the certificate changes
        string? input = null;
        if (!string.IsNullOrEmpty(password) && !string.IsNullOrEmpty(s.User))
        {
            // FreeRDP asks for what the command line lacks, in order: user, domain, password. The user is given; an empty line
            // answers the domain prompt when there is none.
            args.Add("/from-stdin:force");
            input = (string.IsNullOrEmpty(s.Domain) ? "\n" : "") + password + "\n";
        }
        return new(path, args, input);
    }

    /// <summary>
    /// Starts the platform's client on <paramref name="s"/>. Null when it started (and didn't fail within a few seconds), else what
    /// went wrong. <paramref name="tempFolder"/> takes the .rdp file the macOS app and Remmina open.
    /// </summary>
    public static async Task<string?> LaunchAsync(RdpSettings s, string? password, string tempFolder, CancellationToken ct = default)
    {
        if (s.Validate() is { } invalid) return invalid;
        if (await Task.Run(Find, ct).ConfigureAwait(false) is not var (client, path)) return MissingClientMessage;
        var file = client is RdpClient.MacApp or RdpClient.Remmina ? RdpFile.WriteTemp(s, tempFolder) : null;
        var plan = Plan(client, path, s, password, file);
        var psi = new ProcessStartInfo(plan.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = plan.Input is not null,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in plan.Arguments) psi.ArgumentList.Add(a);
        Process process;
        try { process = Process.Start(psi) ?? throw new InvalidOperationException(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"Couldn't start {plan.FileName}: {ex.Message}";
        }
        string? lastError = null;
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) lastError = e.Data;
        };
        process.OutputDataReceived += (_, _) => { }; // drained, so a chatty client never blocks on a full pipe
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        if (plan.Input is { } input)
        {
            try
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), ct).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException) { } // exited before reading: reported below
        }
        // A wrong address, an unknown option or a rejected password ends the client within a few seconds.
        using var early = CancellationTokenSource.CreateLinkedTokenSource(ct);
        early.CancelAfter(TimeSpan.FromSeconds(4));
        try { await process.WaitForExitAsync(early.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; } // still running: connected or asking
        var code = process.ExitCode;
        process.Dispose();
        return code == 0 ? null : $"{Path.GetFileName(plan.FileName)} exited with code {code}{(lastError is null ? "." : ": " + lastError)}";
    }

    static string? OnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    static bool IsFreeRdp3(string path)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(path, "--version") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            if (p is null) return false;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return output.Contains("version 3", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }
}
