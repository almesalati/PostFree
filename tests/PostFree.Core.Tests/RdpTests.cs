using System.Text.Json;
using PostFree.Core.Rdp;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>Remote desktop: the .rdp writer (keys, no password, no injected lines), external-client command lines, settings round-trip.</summary>
public sealed class RdpTests : IDisposable
{
    const string Secret = "p@ss word\"; rm -rf /";

    readonly string _temp = Path.Combine(Path.GetTempPath(), "pf-rdp-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    static readonly RdpSettings Full = new()
    {
        Host = "srv01.corp.example", Port = 3390, User = "alice", Domain = "CORP", Display = RdpDisplay.Fixed, Width = 1600, Height = 900,
        ColorDepth = 24, Drives = true, Printers = true, Audio = RdpAudio.Remote, Admin = true, Performance = RdpPerformance.Low,
        Gateway = RdpGateway.Detect, GatewayHost = "gw.example",
    };

    static Dictionary<string, string> Parse(string text) =>
        text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).ToDictionary(l => l[..l.IndexOf(':', l.IndexOf(':') + 1)], l => l[(l.IndexOf(':', l.IndexOf(':') + 1) + 1)..]);

    [Fact]
    public void Rdp_file_has_the_mstsc_keys()
    {
        var keys = Parse(RdpFile.Write(Full));

        Assert.Equal("srv01.corp.example:3390", keys["full address:s"]);
        Assert.Equal("alice", keys["username:s"]);
        Assert.Equal("CORP", keys["domain:s"]);
        Assert.Equal("1", keys["screen mode id:i"]);
        Assert.Equal("1600", keys["desktopwidth:i"]);
        Assert.Equal("900", keys["desktopheight:i"]);
        Assert.Equal("1", keys["smart sizing:i"]);
        Assert.Equal("0", keys["dynamic resolution:i"]);
        Assert.Equal("24", keys["session bpp:i"]);
        Assert.Equal("*", keys["drivestoredirect:s"]);
        Assert.Equal("1", keys["redirectprinters:i"]);
        Assert.Equal("1", keys["audiomode:i"]);
        Assert.Equal("1", keys["administrative session:i"]);
        Assert.Equal("1", keys["connection type:i"]);
        Assert.Equal("1", keys["disable wallpaper:i"]);
        Assert.Equal("gw.example", keys["gatewayhostname:s"]);
        Assert.Equal("2", keys["gatewayusagemethod:i"]);
        Assert.Equal("1", keys["enablecredsspsupport:i"]);
        Assert.DoesNotContain(keys.Keys, k => k.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Defaults_fit_the_window_and_skip_the_default_port()
    {
        var keys = Parse(RdpFile.Write(new RdpSettings { Host = "fe80::1" }));

        Assert.Equal("[fe80::1]", keys["full address:s"]);
        Assert.Equal("1", keys["dynamic resolution:i"]);
        Assert.Equal("4", keys["gatewayusagemethod:i"]);
        Assert.Equal("1", keys["redirectclipboard:i"]);
        Assert.False(keys.ContainsKey("username:s"));
    }

    [Fact]
    public void Line_breaks_in_values_cannot_add_keys()
    {
        var text = RdpFile.Write(new RdpSettings { Host = "host", User = "bob\r\nalternate shell:s:cmd.exe", Domain = "D\nX" });

        Assert.DoesNotContain("\r\nalternate shell", text, StringComparison.Ordinal);
        Assert.Contains("username:s:bobalternate shell:s:cmd.exe\r\n", text, StringComparison.Ordinal);
        Assert.Contains("domain:s:DX\r\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Temp_file_is_utf16_with_bom_and_holds_no_password()
    {
        var path = RdpFile.WriteTemp(Full with { User = "Zoë" }, _temp);
        var bytes = File.ReadAllBytes(path);

        Assert.Equal(_temp, Path.GetDirectoryName(path));
        Assert.Equal([0xFF, 0xFE], bytes[..2]);
        Assert.Contains("username:s:Zoë\r\n", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void Old_temp_files_are_removed_on_the_next_write()
    {
        var old = RdpFile.WriteTemp(Full, _temp);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));
        var recent = RdpFile.WriteTemp(Full, _temp);
        var next = RdpFile.WriteTemp(Full, _temp);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(next));
    }

    [Fact]
    public void FreeRdp_gets_the_password_on_stdin_only()
    {
        var plan = RdpLauncher.Plan(RdpClient.FreeRdp3, "/usr/bin/xfreerdp3", Full, Secret, null);

        Assert.DoesNotContain(plan.Arguments, a => a.Contains("p@ss", StringComparison.Ordinal));
        Assert.Contains("/from-stdin:force", plan.Arguments);
        Assert.Equal(Secret + "\n", plan.Input); // the domain is given: no empty domain line
        Assert.Equal(
            ["/v:srv01.corp.example:3390", "/u:alice", "/d:CORP", "/t:alice@srv01.corp.example:3390", "/size:1600x900", "/smart-sizing", "/bpp:24", "+clipboard",
             "+home-drive", "/printer", "/audio-mode:1", "/admin", "/network:modem", "/gateway:g:gw.example,usage-method:detect", "/cert:tofu", "/from-stdin:force"],
            plan.Arguments);
    }

    [Fact]
    public void FreeRdp_answers_the_domain_prompt_when_there_is_none()
    {
        var plan = RdpLauncher.Plan(RdpClient.FreeRdp2, "xfreerdp", new RdpSettings { Host = "h", User = "u", Display = RdpDisplay.FullScreen, MultiMonitor = true, Nla = false }, "pw", null);

        Assert.Equal("\npw\n", plan.Input);
        Assert.Contains("/f", plan.Arguments);
        Assert.Contains("/multimon", plan.Arguments);
        Assert.Contains("/sec:tls", plan.Arguments);
        Assert.Contains("/cert-tofu", plan.Arguments); // FreeRDP 2 spelling
    }

    [Fact]
    public void Without_a_password_or_user_nothing_is_read_from_stdin()
    {
        Assert.Null(RdpLauncher.Plan(RdpClient.FreeRdp3, "x", new RdpSettings { Host = "h", User = "u" }, null, null).Input);
        var noUser = RdpLauncher.Plan(RdpClient.FreeRdp3, "x", new RdpSettings { Host = "h" }, "pw", null);
        Assert.Null(noUser.Input);
        Assert.DoesNotContain(noUser.Arguments, a => a.Contains("pw", StringComparison.Ordinal) || a.StartsWith("/from-stdin", StringComparison.Ordinal));
    }

    [Fact]
    public void File_clients_open_the_rdp_file_without_the_password()
    {
        var mac = RdpLauncher.Plan(RdpClient.MacApp, "Windows App", Full, Secret, "/tmp/a.rdp");
        var remmina = RdpLauncher.Plan(RdpClient.Remmina, "/usr/bin/remmina", Full, Secret, "/tmp/a.rdp");

        Assert.Equal("open", mac.FileName);
        Assert.Equal(["-a", "Windows App", "/tmp/a.rdp"], mac.Arguments);
        Assert.Null(mac.Input);
        Assert.Equal(["-c", "/tmp/a.rdp"], remmina.Arguments);
        Assert.Null(remmina.Input);
    }

    [Fact]
    public void Settings_round_trip_through_json()
    {
        List<RdpSettings> recent = [Full, new() { Host = "plain" }];
        var json = JsonSerializer.Serialize(recent, WorkspaceStore.Json);
        var back = JsonSerializer.Deserialize<List<RdpSettings>>(json, WorkspaceStore.Json)!;

        Assert.Equal(recent, back);
        Assert.Contains("\"display\": \"Fixed\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("assword", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_and_names()
    {
        Assert.NotNull(new RdpSettings().Validate());
        Assert.NotNull(new RdpSettings { Host = "a b" }.Validate());
        Assert.NotNull(new RdpSettings { Host = "h", Port = 0 }.Validate());
        Assert.NotNull(new RdpSettings { Host = "h", Display = RdpDisplay.Fixed, Width = 100 }.Validate());
        Assert.Null(new RdpSettings { Host = "h" }.Validate());
        Assert.Equal("h", new RdpSettings { Host = "h" }.Name);
        Assert.Equal(new RdpSettings { Host = "H", User = "U" }.Key, new RdpSettings { Host = "h", User = "u" }.Key);
    }

    [Fact]
    public void Disconnect_reasons_read_as_sentences()
    {
        Assert.True(RdpDisconnect.IsNormal(1));
        Assert.False(RdpDisconnect.IsNormal(516));
        Assert.StartsWith("Couldn't reach the host", RdpDisconnect.Describe(516), StringComparison.Ordinal);
        Assert.Contains("password", RdpDisconnect.Describe(2055), StringComparison.Ordinal);
        Assert.Equal("Disconnected (code 12345).", RdpDisconnect.Describe(12345));
    }
}
