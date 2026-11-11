using System.Globalization;
using System.Net;
using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>A command run in a VM by its guest agent: exit code, output and errors (the agent caps them; <see cref="Truncated"/>).</summary>
public sealed record PveAgentExec(int? ExitCode, string Out, string Err, bool Truncated);

/// <summary>A mounted file system inside a VM.</summary>
public sealed record PveAgentFs(string Mount, string Type, long? Used, long? Total);

/// <summary>What a VM's guest agent tells: OS, kernel, host name, file systems, signed-in users; null where the agent can't say.</summary>
public sealed record PveAgentInfo(string? Os, string? Kernel, string? HostName, IReadOnlyList<PveAgentFs> FileSystems, IReadOnlyList<string>? Users);

public sealed partial class PveClient
{
    /// <summary>The agent's answer to a read ("get-osinfo"): its <c>result</c>; Undefined when the agent doesn't answer (Proxmox's 500).</summary>
    async Task<JsonElement> AgentGetAsync(PveGuest guest, string command, CancellationToken ct)
    {
        try
        {
            var data = await GetAsync($"{guest.Path}/agent/{command}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
            return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("result", out var r) ? r : data;
        }
        catch (PveApiException ex) when ((int)ex.Status >= 500) { return default; }
    }

    async Task<JsonElement> AgentPostAsync(PveGuest guest, string command, IEnumerable<KeyValuePair<string, string>>? form, CancellationToken ct)
    {
        var data = await WriteAsync(HttpMethod.Post, $"{guest.Path}/agent/{command}", form, PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("result", out var r) ? r : data;
    }

    /// <summary>Does the VM's guest agent answer? (False when it isn't running, or the VM is off.)</summary>
    public async Task<bool> AgentPingAsync(PveGuest guest, CancellationToken ct)
    {
        try
        {
            await CallAsync(HttpMethod.Post, $"{guest.Path}/agent/ping", null, ct).ConfigureAwait(false);
            return true;
        }
        catch (PveApiException ex) when ((int)ex.Status >= 500) { return false; }
    }

    /// <summary>OS, host name, file systems and users, read at once; what the agent doesn't answer stays null.</summary>
    public async Task<PveAgentInfo> AgentInfoAsync(PveGuest guest, CancellationToken ct)
    {
        var os = AgentGetAsync(guest, "get-osinfo", ct);
        var host = AgentGetAsync(guest, "get-host-name", ct);
        var fs = AgentGetAsync(guest, "get-fsinfo", ct);
        var users = AgentGetAsync(guest, "get-users", ct);
        await Task.WhenAll(os, host, fs, users).ConfigureAwait(false);
        static long? L(JsonElement e, string key) => long.TryParse(Str(e, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        var o = await os.ConfigureAwait(false);
        return new(
            Str(o, "pretty-name") ?? Str(o, "name"),
            Str(o, "kernel-release"),
            Str(await host.ConfigureAwait(false), "host-name"),
            [.. Items(await fs.ConfigureAwait(false)).Select(f => new PveAgentFs(Str(f, "mountpoint") ?? Str(f, "name") ?? "", Str(f, "type") ?? "", L(f, "used-bytes"), L(f, "total-bytes")))
                .Where(f => f.Mount.Length > 0).OrderBy(f => f.Mount, StringComparer.Ordinal)],
            (await users.ConfigureAwait(false)) is { ValueKind: JsonValueKind.Array } u ? [.. Items(u).Select(x => Str(x, "user") ?? "").Where(x => x.Length > 0).Distinct()] : null);
    }

    /// <summary>
    /// Runs <paramref name="command"/> (the program, then its arguments) in the VM and waits for it to end; <paramref name="input"/>
    /// goes to its standard input. Cancelling stops the wait only: the command goes on in the guest.
    /// </summary>
    public async Task<PveAgentExec> AgentExecAsync(PveGuest guest, IReadOnlyList<string> command, string? input, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. command.Select(c => P("command", c))];
        if (input is { Length: > 0 }) form.Add(P("input-data", input));
        var started = await WriteAsync(HttpMethod.Post, $"{guest.Path}/agent/exec", form, PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        var pid = Str(started, "pid") ?? throw new PveApiException(HttpStatusCode.OK, "The guest agent started no process.");
        var delay = TimeSpan.FromMilliseconds(200);
        while (true)
        {
            var s = await GetAsync($"{guest.Path}/agent/exec-status?pid={E(pid)}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
            if (Str(s, "exited") is "1" or "true")
                return new(int.TryParse(Str(s, "exitcode"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? code : null, Str(s, "out-data") ?? "", Str(s, "err-data") ?? "",
                    Str(s, "out-truncated") is "1" or "true" || Str(s, "err-truncated") is "1" or "true");
            await Task.Delay(delay, ct).ConfigureAwait(false);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 1000));
        }
    }

    /// <summary>A file's content from inside the VM (the agent reads at most 16 MiB: <c>Truncated</c>).</summary>
    public async Task<(string Content, bool Truncated)> AgentReadFileAsync(PveGuest guest, string path, CancellationToken ct)
    {
        var data = await GetAsync($"{guest.Path}/agent/file-read?file={E(path)}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return (Str(data, "content") ?? "", Str(data, "truncated") is "1" or "true");
    }

    /// <summary>Writes a file inside the VM (replacing it); Proxmox takes at most 60 KiB of content.</summary>
    public async Task AgentWriteFileAsync(PveGuest guest, string path, string content, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"{guest.Path}/agent/file-write", [P("file", path), P("content", content)], ct).ConfigureAwait(false);

    /// <summary>Sets a user's password inside the VM.</summary>
    public async Task AgentSetPasswordAsync(PveGuest guest, string user, string password, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"{guest.Path}/agent/set-user-password", [P("username", user), P("password", password)], ct).ConfigureAwait(false);

    /// <summary>
    /// An agent command without arguments: "fsfreeze-freeze", "fsfreeze-thaw" (the number of file systems), "fsfreeze-status"
    /// ("frozen", "thawed"), "fstrim"; its result as text.
    /// </summary>
    public async Task<string> AgentCommandAsync(PveGuest guest, string command, CancellationToken ct)
    {
        var result = await AgentPostAsync(guest, command, null, ct).ConfigureAwait(false);
        return result.ValueKind switch { JsonValueKind.String => result.GetString()!, JsonValueKind.Undefined or JsonValueKind.Null => "", _ => result.GetRawText() };
    }
}
