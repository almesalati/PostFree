using System.Text.Json;
using System.Text.RegularExpressions;

namespace PostFree.Core.Ansible;

/// <summary>A host's outcome for one task, worst first when a loop has several (failed beats changed beats ok).</summary>
public enum AnsibleHostStatus { None, Skipped, Ok, Changed, Rescued, Ignored, Unreachable, Failed }

/// <summary>One task (or handler) of a run: each host's outcome and, for failures, the message.</summary>
public sealed class AnsibleTaskResult(string play, string task, bool isHandler)
{
    public string Play { get; } = play;
    public string Task { get; } = task;
    public bool IsHandler { get; } = isHandler;
    public Dictionary<string, AnsibleHostStatus> Hosts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Messages { get; } = new(StringComparer.Ordinal);
}

/// <summary>A host's PLAY RECAP line.</summary>
public sealed record AnsibleRecap(string Host, int Ok, int Changed, int Unreachable, int Failed, int Skipped, int Rescued, int Ignored)
{
    public bool IsFailed => Failed > 0 || Unreachable > 0;
}

/// <summary>
/// The structured view of a run, parsed line by line from ansible-playbook's default output (no colour): plays, tasks with each
/// host's outcome, and the PLAY RECAP. Feed lines as they arrive; read <see cref="Version"/> to see whether anything changed.
/// </summary>
// NOTE: parses the default stdout callback (what a person reads), so the log streams; the json callback would give exact results but
// only when the run ends. Custom callbacks or ansible.cfg's stdout_callback are overridden by the runner's environment.
public sealed partial class AnsibleRunResult
{
    public List<string> Plays { get; } = [];
    public List<AnsibleTaskResult> Tasks { get; } = [];
    /// <summary>Hosts in the order they first reported.</summary>
    public List<string> Hosts { get; } = [];
    public List<AnsibleRecap> Recap { get; } = [];
    /// <summary>ERROR! lines (a syntax error, a missing file) and [WARNING] lines.</summary>
    public List<string> Errors { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>Bumped on every change, for a cheap "did anything change since I looked" check.</summary>
    public int Version { get; private set; }

    string _play = "";
    AnsibleTaskResult? _task;
    string? _lastFailed;
    bool _inRecap;

    public static AnsibleRunResult Parse(IEnumerable<string> lines)
    {
        var r = new AnsibleRunResult();
        foreach (var l in lines) r.Feed(l);
        return r;
    }

    public static string StripAnsi(string line) => line.Contains('\x1b') ? AnsiRegex().Replace(line, "") : line;

    public void Feed(string raw)
    {
        var line = StripAnsi(raw).TrimEnd();
        if (line.Length == 0) return;
        if (HeaderRegex().Match(line) is { Success: true } h)
        {
            var title = h.Groups[2].Value;
            switch (h.Groups[1].Value)
            {
                case "PLAY":
                    _play = title;
                    Plays.Add(title);
                    _task = null;
                    break;
                default:
                    Tasks.Add(_task = new AnsibleTaskResult(_play, title, h.Groups[1].Value == "RUNNING HANDLER"));
                    break;
            }
            _inRecap = false;
            Version++;
            return;
        }
        if (RecapHeaderRegex().IsMatch(line))
        {
            _inRecap = true;
            _task = null;
            Version++;
            return;
        }
        if (_inRecap && RecapRegex().Match(line) is { Success: true } rc)
        {
            int N(string g) => rc.Groups[g].Success ? int.Parse(rc.Groups[g].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
            var host = rc.Groups["host"].Value;
            Recap.RemoveAll(x => x.Host == host);
            Recap.Add(new(host, N("ok"), N("changed"), N("unreachable"), N("failed"), N("skipped"), N("rescued"), N("ignored")));
            AddHost(host);
            Version++;
            return;
        }
        if (line.StartsWith("ERROR!", StringComparison.Ordinal)) { Errors.Add(line); Version++; return; }
        if (line.StartsWith("[WARNING]", StringComparison.Ordinal)) { Warnings.Add(line); Version++; return; }
        if (line == "...ignoring")
        {
            if (_task is not null && _lastFailed is { } failedHost) _task.Hosts[failedHost] = AnsibleHostStatus.Ignored;
            Version++;
            return;
        }
        if (_task is null || ResultRegex().Match(line) is not { Success: true } m) return;
        var status = m.Groups["status"].Value switch
        {
            "ok" => AnsibleHostStatus.Ok,
            "changed" => AnsibleHostStatus.Changed,
            "skipping" => AnsibleHostStatus.Skipped,
            "unreachable" => AnsibleHostStatus.Unreachable,
            _ => m.Groups["rest"].Value.Contains("UNREACHABLE!", StringComparison.Ordinal) ? AnsibleHostStatus.Unreachable : AnsibleHostStatus.Failed,
        };
        var name = m.Groups["host"].Value;
        AddHost(name);
        if (!_task.Hosts.TryGetValue(name, out var current) || status > current) _task.Hosts[name] = status;
        if (status is AnsibleHostStatus.Failed or AnsibleHostStatus.Unreachable)
        {
            _lastFailed = name;
            if (Message(m.Groups["rest"].Value) is { } msg) _task.Messages[name] = msg;
        }
        Version++;
    }

    void AddHost(string host)
    {
        if (!Hosts.Contains(host)) Hosts.Add(host);
    }

    /// <summary>The msg (or stderr) of a result's JSON (<c>=&gt; {"msg": …}</c>), when it's on the line.</summary>
    static string? Message(string rest)
    {
        var at = rest.IndexOf("=> {", StringComparison.Ordinal);
        if (at < 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(rest[(at + 3)..]);
            foreach (var key in new[] { "msg", "stderr", "module_stderr" })
                if (doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) return s;
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>Each host's worst outcome over the run (from the recap when there is one).</summary>
    public AnsibleHostStatus HostSummary(string host)
    {
        if (Recap.Find(r => r.Host == host) is { } rc)
            return rc.Failed > 0 ? AnsibleHostStatus.Failed : rc.Unreachable > 0 ? AnsibleHostStatus.Unreachable : rc.Changed > 0 ? AnsibleHostStatus.Changed : AnsibleHostStatus.Ok;
        return Tasks.Select(t => t.Hosts.GetValueOrDefault(host)).DefaultIfEmpty().Max();
    }

    [GeneratedRegex(@"\x1b\[[0-9;?]*[A-Za-z]")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"^(PLAY|TASK|RUNNING HANDLER) \[(.*)\] \**$")]
    private static partial Regex HeaderRegex();

    [GeneratedRegex(@"^PLAY RECAP \**$")]
    private static partial Regex RecapHeaderRegex();

    [GeneratedRegex(@"^(?<host>\S+)\s+:\s+ok=(?<ok>\d+)\s+changed=(?<changed>\d+)\s+unreachable=(?<unreachable>\d+)\s+failed=(?<failed>\d+)(?:\s+skipped=(?<skipped>\d+))?(?:\s+rescued=(?<rescued>\d+))?(?:\s+ignored=(?<ignored>\d+))?")]
    private static partial Regex RecapRegex();

    [GeneratedRegex(@"^(?<status>ok|changed|skipping|fatal|failed|unreachable): \[(?<host>[^\]\s]+)(?: -> [^\]]+)?\](?<rest>.*)$")]
    private static partial Regex ResultRegex();
}
