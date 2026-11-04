using System.Text.Json;

namespace PostFree.Core.ServerOps;

/// <summary>A systemd unit: list-units' columns plus its unit-file state (enabled, disabled, static…, empty when it has no file).</summary>
public sealed record SystemdUnit(string Name, string Load, string Active, string Sub, string Description, string FileState = "")
{
    /// <summary>"service", "timer", "socket"…: the part after the last dot.</summary>
    public string Type => Name.LastIndexOf('.') is var i and >= 0 ? Name[(i + 1)..] : "";
    public bool IsFailed => Active == "failed";
    public bool IsActive => Active is "active" or "reloading" or "activating";
}

/// <summary>A docker container (<c>docker ps -a --format '{{json .}}'</c>).</summary>
public sealed record DockerContainer(string Id, string Name, string Image, string State, string Status, string Ports)
{
    public bool IsRunning => State is "running" or "restarting";
}

/// <summary>systemd units and docker containers: commands and parsers.</summary>
public static class Services
{
    /// <summary>
    /// Every unit as JSON (systemd 246+); older systemctl fails on --output=json (or ignores it and prints its table), and the
    /// table is read instead. Then the unit files for their enabled state.
    /// </summary>
    public const string ListCommand =
        "export LC_ALL=C; systemctl list-units --all --output=json --no-pager 2>/dev/null || systemctl list-units --all --no-legend --no-pager --plain; " +
        "echo @@files; systemctl list-unit-files --no-legend --no-pager --plain 2>/dev/null";

    public static readonly string[] Actions = ["start", "stop", "restart", "reload", "enable", "disable"];

    /// <summary>The command of a unit action (needs root: run it through <see cref="Sudo"/>).</summary>
    public static string ActionCommand(string action, string unit) =>
        Array.IndexOf(Actions, action) < 0 ? throw new ArgumentException($"Unknown unit action {action}.", nameof(action)) : $"systemctl {action} -- {Sudo.Quote(unit)}";

    /// <summary>The details pane: status and the newest journal lines of a unit.</summary>
    public static string DetailsCommand(string unit, int lines = 200) =>
        $"export LC_ALL=C; systemctl status --no-pager -l -n 0 -- {Sudo.Quote(unit)} 2>&1; echo; echo '----- journal -----'; journalctl --no-pager -o short-iso -n {lines} -u {Sudo.Quote(unit)} 2>&1";

    public static List<SystemdUnit> ParseUnits(string output)
    {
        var s = LinuxStats.Sections("@@units\n" + output);
        var files = s.GetValueOrDefault("files", []).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(f => f.Length >= 2)
            .GroupBy(f => f[0]).ToDictionary(g => g.Key, g => g.First()[1], StringComparer.Ordinal);
        var lines = s["units"];
        var text = string.Join('\n', lines).Trim();
        var units = text.StartsWith('[') ? FromJson(text) : FromTable(lines);
        return [.. units.Select(u => files.TryGetValue(u.Name, out var state) ? u with { FileState = state } : u)];
    }

    static List<SystemdUnit> FromJson(string json)
    {
        List<SystemdUnit> units = [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return units;
            foreach (var e in doc.RootElement.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object) units.Add(new(Str(e, "unit"), Str(e, "load"), Str(e, "active"), Str(e, "sub"), Str(e, "description")));
        }
        catch (JsonException) { } // cut short: what was read so far is not kept either
        return units;
    }

    /// <summary>"UNIT LOAD ACTIVE SUB DESCRIPTION" rows; a failed unit may lead with "●" even in --plain; the legend after the table is skipped.</summary>
    static List<SystemdUnit> FromTable(IEnumerable<string> lines)
    {
        List<SystemdUnit> units = [];
        foreach (var raw in lines)
        {
            var line = raw.TrimStart('●', '*', ' ');
            if (line.Length == 0)
            {
                if (units.Count > 0) break; // the legend follows the table after an empty line
                continue;
            }
            var f = line.Split(' ', 5, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 4 || f[0] == "UNIT") continue;
            units.Add(new(f[0], f[1], f[2], f[3], f.Length > 4 ? f[4].Trim() : ""));
        }
        return units;
    }

    static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // ---- docker ----

    public const string DockerListCommand = "docker ps -a --no-trunc --format '{{json .}}'";

    public static string DockerActionCommand(string action, string id) =>
        action is "start" or "stop" or "restart" ? $"docker {action} -- {Sudo.Quote(id)}" : throw new ArgumentException($"Unknown container action {action}.", nameof(action));

    /// <summary>Docker refused the socket: the user isn't in the docker group (run it with sudo).</summary>
    public static bool IsDockerPermissionError(string error) => error.Contains("permission denied", StringComparison.OrdinalIgnoreCase) && error.Contains("docker", StringComparison.OrdinalIgnoreCase);

    public static List<DockerContainer> ParseContainers(string output)
    {
        List<DockerContainer> list = [];
        foreach (var line in output.Split('\n'))
        {
            var t = line.Trim();
            if (!t.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(t);
                var e = doc.RootElement;
                var id = Str(e, "ID");
                list.Add(new(id.Length > 12 ? id[..12] : id, Str(e, "Names"), Str(e, "Image"), Str(e, "State").ToLowerInvariant(), Str(e, "Status"), Str(e, "Ports")));
            }
            catch (JsonException) { }
        }
        return list;
    }
}
