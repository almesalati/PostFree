using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PostFree.Core.Ssh;
using PostFree.Core.Terminal;

namespace PostFree.Core.Proxmox;

/// <summary>What a guest's power action does (<see cref="PveClient.PowerAsync"/>). Reset, suspend and resume are for VMs.</summary>
public enum PvePower { Start, Shutdown, Stop, Reboot, Reset, Suspend, Resume }

/// <summary>The range of <c>rrddata</c> samples.</summary>
public enum PveTimeframe { Hour, Day, Week, Month, Year }

/// <summary>
/// The Proxmox VE API (<c>/api2/json/…</c>) of one connection: one <see cref="HttpClient"/> (gzip, pooled), reused for every call;
/// thread-safe. Signs in with an API token header, or with a password ticket (<c>PVEAuthCookie</c> plus the CSRF header on writes,
/// renewed after an hour, a second factor asked through <see cref="SecondFactor"/>). TLS: a certificate the system trusts, or the
/// pinned one; anything else fails with <see cref="PveCertificateException"/> carrying the fingerprint to pin. Responses are parsed
/// with source-generated metadata on the pool, never on the caller's thread. Mutating calls return the task's UPID
/// (<see cref="WaitForTaskAsync"/>). Dispose when the connection's settings change.
/// </summary>
public sealed partial class PveClient : IDisposable
{
    readonly HttpClient _http;
    /// <summary>Uploads: the same handler (connections, TLS check) without the 60 s timeout.</summary>
    readonly Lazy<HttpClient> _uploads;
    readonly SemaphoreSlim _login = new(1, 1);
    string? _ticket, _csrf;
    long _ticketAt;
    volatile Seen? _rejected;

    sealed record Seen(string Fingerprint, string Subject);

    /// <summary>A ticket is valid for two hours; it is renewed (the old ticket as the password, no second factor) after one.</summary>
    static readonly TimeSpan RenewAfter = TimeSpan.FromHours(1), TicketLife = TimeSpan.FromHours(2) - TimeSpan.FromMinutes(5);

    public PveClient(PveTarget target) : this(target, null) { }

    /// <param name="handler">Tests: a fake transport (no TLS then).</param>
    internal PveClient(PveTarget target, HttpMessageHandler? handler)
    {
        Target = target;
        if (handler is null)
        {
            var sockets = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(10),
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false,
            };
            sockets.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) => Check(cert, errors);
            handler = sockets;
        }
        _http = new HttpClient(handler) { BaseAddress = target.ApiUrl, Timeout = TimeSpan.FromSeconds(60) };
        if (target.Auth == PveAuthKind.ApiToken) _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", TokenHeader);
        var shared = handler;
        _uploads = new(() =>
        {
            var http = new HttpClient(shared, disposeHandler: false) { BaseAddress = target.ApiUrl, Timeout = Timeout.InfiniteTimeSpan };
            if (target.Auth == PveAuthKind.ApiToken) http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", TokenHeader);
            return http;
        });
    }

    public PveTarget Target { get; }

    /// <summary>An API token's header: "PVEAPIToken=user@realm!id=secret"; Backup Server's "PBSAPIToken=user@realm!id:secret".</summary>
    string TokenHeader => Target.IsBackupServer ? $"PBSAPIToken={AuthUser}:{Target.Secret}" : $"PVEAPIToken={AuthUser}={Target.Secret}";

    /// <summary>The ticket's cookie: PVEAuthCookie, or Backup Server's PBSAuthCookie.</summary>
    string CookieName => Target.IsBackupServer ? "PBSAuthCookie" : "PVEAuthCookie";

    /// <summary>The node a task ran on: the UPID's (VE), "localhost" (a Backup Server is one node, by that name in its API).</summary>
    string TaskNode(string upid) => Target.IsBackupServer ? "localhost" : NodeOf(upid);

    /// <summary>The API user: <c>root@pam</c>, or <c>root@pam!tokenid</c> with a token.</summary>
    public string AuthUser => Target.Auth == PveAuthKind.ApiToken
        ? Target.TokenId!.Contains('!', StringComparison.Ordinal) ? Target.TokenId : $"{Target.User}!{Target.TokenId}"
        : Target.User;

    /// <summary>
    /// Asked when a password login needs a second factor: return the code ("123456" is taken as TOTP; "recovery:…", "yubico:…" as
    /// given), or null to give up (the call then fails with 401). Called from the pool, not the UI thread.
    /// </summary>
    public Func<PveSecondFactor, CancellationToken, Task<string?>>? SecondFactor { get; set; }

    public void Dispose()
    {
        if (_uploads.IsValueCreated) _uploads.Value.Dispose();
        _http.Dispose();
        _login.Dispose();
    }

    // ---- TLS ----

    /// <summary>"AA:BB:…": a certificate's SHA-256, as Proxmox shows it.</summary>
    public static string FingerprintOf(X509Certificate cert) => BitConverter.ToString(cert.GetCertHash(HashAlgorithmName.SHA256)).Replace('-', ':');

    /// <summary>The same fingerprint, whatever the case and separators.</summary>
    public static bool SameFingerprint(string a, string b) =>
        string.Equals(a.Replace(":", "", StringComparison.Ordinal).Trim(), b.Replace(":", "", StringComparison.Ordinal).Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>A certificate the system trusts (for the host name), or the pinned one.</summary>
    public static bool Accepts(X509Certificate? cert, SslPolicyErrors errors, string? pinned) =>
        errors == SslPolicyErrors.None || cert is not null && pinned is { Length: > 0 } && SameFingerprint(FingerprintOf(cert), pinned);

    bool Check(X509Certificate? cert, SslPolicyErrors errors)
    {
        if (Accepts(cert, errors, Target.Fingerprint)) return true;
        if (cert is not null) _rejected = new(FingerprintOf(cert), cert.Subject);
        return false;
    }

    /// <summary>The TLS check for other sockets to this server (the VNC websocket): null without a pinned certificate (the system's check).</summary>
    // NOTE: the callback gets the certificate only, so a certificate other than the pinned one passes when its chain builds to a
    // system root, without the host-name check. The upgrade is a RemoteCertificateValidationCallback in VncEndpoint (Accepts above).
    public Func<X509Certificate2?, bool>? CertificateCheck => Target.Fingerprint is { Length: > 0 } pinned
        ? cert =>
        {
            if (cert is null) return false;
            if (SameFingerprint(FingerprintOf(cert), pinned)) return true;
            using var chain = new X509Chain();
            return chain.Build(cert);
        }
        : null;

    Exception Rejected(Exception inner) => _rejected is { } seen
        ? new PveCertificateException(seen.Fingerprint, seen.Subject, Target.Fingerprint is { Length: > 0 })
        : inner;

    // ---- Transport ----

    /// <summary>Path segment escaping (node and storage names, volume ids).</summary>
    public static string E(string segment) => Uri.EscapeDataString(segment);

    static string Query(string path, params (string Key, string? Value)[] args)
    {
        var q = string.Join('&', args.Where(a => a.Value is not null).Select(a => $"{a.Key}={E(a.Value!)}"));
        return q.Length == 0 ? path : $"{path}?{q}";
    }

    /// <summary>The headers that authenticate a request to this server (the websockets need them too).</summary>
    public async Task<IReadOnlyList<KeyValuePair<string, string>>> AuthHeadersAsync(CancellationToken ct)
    {
        if (Target.Auth == PveAuthKind.ApiToken) return [new("Authorization", TokenHeader)];
        await EnsureTicketAsync(false, ct).ConfigureAwait(false);
        return [new("Cookie", $"{CookieName}={_ticket}")];
    }

    Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string>>? form, CancellationToken ct) =>
        SendAsync(method, path, () => form is not null || method == HttpMethod.Post || method == HttpMethod.Put ? new FormUrlEncodedContent(form ?? []) : null, _http, ct);

    /// <param name="content">Made again for the retry after a renewed sign-in (an upload opens its file again).</param>
    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Func<HttpContent?> content, HttpClient http, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await EnsureTicketAsync(attempt > 0, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, path);
            request.Content = content();
            if (Target.Auth == PveAuthKind.Password)
            {
                request.Headers.TryAddWithoutValidation("Cookie", $"{CookieName}={_ticket}");
                if (method != HttpMethod.Get) request.Headers.TryAddWithoutValidation("CSRFPreventionToken", _csrf);
            }
            HttpResponseMessage response;
            try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false); }
            catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException) { throw Rejected(ex); }
            if (response.StatusCode == HttpStatusCode.Unauthorized && Target.Auth == PveAuthKind.Password && attempt == 0)
            {
                response.Dispose(); // the ticket expired or the server restarted: sign in again, once
                continue;
            }
            if (response.IsSuccessStatusCode) return response;
            using (response) throw await FailureAsync(response, ct).ConfigureAwait(false);
        }
    }

    static async Task<PveApiException> FailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        // Proxmox puts the error in the status line; parameter errors come in the body's "errors".
        var reason = response.ReasonPhrase?.Trim();
        try
        {
            var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String && m.GetString()!.Trim() is { Length: > 0 } message) reason = message;
                if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                    reason += " " + string.Join("; ", errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value.ToString().Trim()}"));
            }
        }
        catch (JsonException) { }
        var text = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Not authorised: check the user, realm and password or token.",
            HttpStatusCode.Forbidden => $"Not allowed: {reason ?? "this user's permissions don't allow it"}.",
            _ => $"{(int)response.StatusCode} {reason}",
        };
        return new PveApiException(response.StatusCode, text.Trim());
    }

    async Task<T?> GetAsync<T>(string path, JsonTypeInfo<PveData<T>> info, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return (await JsonSerializer.DeserializeAsync(stream, info, ct).ConfigureAwait(false) ?? new()).Data;
    }

    async Task<T> WriteAsync<T>(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string>>? form, JsonTypeInfo<PveData<T>> info, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, form, ct).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return (await JsonSerializer.DeserializeAsync(stream, info, ct).ConfigureAwait(false) ?? new()).Data
            ?? throw new PveApiException(response.StatusCode, $"{path}: the answer has no data.");
    }

    /// <summary>A POST / PUT / DELETE; its data as text (a task's UPID), or null when it has none.</summary>
    async Task<string?> CallAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string>>? form, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, form, ct).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var data = (await JsonSerializer.DeserializeAsync(stream, PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false))?.Data;
        return data?.ValueKind switch
        {
            JsonValueKind.String => data.Value.GetString(),
            JsonValueKind.Number => data.Value.GetRawText(),
            _ => null,
        };
    }

    async Task<string> TaskAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string>>? form, CancellationToken ct) =>
        await CallAsync(method, path, form, ct).ConfigureAwait(false) ?? throw new PveApiException(HttpStatusCode.OK, $"{path}: no task was started.");

    static KeyValuePair<string, string> P(string key, string value) => new(key, value);
    static KeyValuePair<string, string> P(string key, int value) => new(key, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    static KeyValuePair<string, string> P(string key, bool value) => new(key, value ? "1" : "0");

    // ---- Sign-in ----

    async Task EnsureTicketAsync(bool force, CancellationToken ct)
    {
        if (Target.Auth != PveAuthKind.Password || !force && _ticket is not null && Stopwatch.GetElapsedTime(_ticketAt) < RenewAfter) return;
        var seen = _ticketAt;
        await _login.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ticketAt != seen) return; // another call signed in meanwhile
            var renew = !force && _ticket is not null && Stopwatch.GetElapsedTime(_ticketAt) < TicketLife;
            var t = await TicketAsync([P("username", Target.User), P("password", renew ? _ticket! : Target.Secret ?? ""), P("new-format", true)], ct).ConfigureAwait(false);
            if (t.NeedTFA == 1)
            {
                var code = SecondFactor is { } ask ? await ask(new PveSecondFactor(Target.User, FactorKinds(t.Ticket)), ct).ConfigureAwait(false) : null;
                if (string.IsNullOrWhiteSpace(code)) throw new PveApiException(HttpStatusCode.Unauthorized, "This account needs a second factor to sign in.");
                code = code.Trim();
                t = await TicketAsync([P("username", Target.User), P("tfa-challenge", t.Ticket ?? ""), P("password", code.Contains(':', StringComparison.Ordinal) ? code : "totp:" + code)], ct)
                    .ConfigureAwait(false);
                if (t.NeedTFA == 1) throw new PveApiException(HttpStatusCode.Unauthorized, "The second factor was not accepted.");
            }
            (_ticket, _csrf, _ticketAt) = (t.Ticket, t.CSRFPreventionToken, Stopwatch.GetTimestamp());
        }
        finally { _login.Release(); }
    }

    async Task<PveTicket> TicketAsync(KeyValuePair<string, string>[] form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        HttpResponseMessage response;
        try { response = await _http.PostAsync("access/ticket", content, ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException) { throw Rejected(ex); }
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new PveApiException(HttpStatusCode.Unauthorized, "Sign-in failed: check the user (with its realm, such as root@pam) and the password.");
            if (!response.IsSuccessStatusCode) throw await FailureAsync(response, ct).ConfigureAwait(false);
            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var t = (await JsonSerializer.DeserializeAsync(stream, PveJsonContext.Default.PveDataPveTicket, ct).ConfigureAwait(false))?.Data;
            return t?.Ticket is { Length: > 0 } ? t : throw new PveApiException(response.StatusCode, "Sign-in failed: the server sent no ticket.");
        }
    }

    /// <summary>A half-signed ticket ("PVE:!tfa!{challenge}:…") names the factors the account has; TOTP when it can't be read.</summary>
    internal static IReadOnlyList<string> FactorKinds(string? ticket)
    {
        var at = ticket?.IndexOf("!tfa!", StringComparison.Ordinal) ?? -1;
        if (at < 0) return ["totp"];
        var end = ticket!.IndexOf(':', at);
        try
        {
            using var doc = JsonDocument.Parse(Uri.UnescapeDataString(ticket[(at + 5)..(end < 0 ? ticket.Length : end)]));
            List<string> kinds = [.. doc.RootElement.EnumerateObject()
                .Where(p => p.Value.ValueKind is not (JsonValueKind.False or JsonValueKind.Null) && p.Value.ToString() != "unavailable")
                .Select(p => p.Name)];
            return kinds.Count > 0 ? kinds : ["totp"];
        }
        catch (JsonException) { return ["totp"]; }
    }

    // ---- Inventory ----

    public async Task<PveVersion> VersionAsync(CancellationToken ct) =>
        await GetAsync("version", PveJsonContext.Default.PveDataPveVersion, ct).ConfigureAwait(false) ?? new();

    public async Task<PveClusterStatus[]> ClusterStatusAsync(CancellationToken ct) =>
        await GetAsync("cluster/status", PveJsonContext.Default.PveDataPveClusterStatusArray, ct).ConfigureAwait(false) ?? [];

    /// <summary>Every node, guest, storage and pool with its usage, in one call: the pane's poll. <paramref name="type"/>: "vm", "node", "storage".</summary>
    public async Task<PveResource[]> ResourcesAsync(CancellationToken ct, string? type = null) =>
        await GetAsync(Query("cluster/resources", ("type", type)), PveJsonContext.Default.PveDataPveResourceArray, ct).ConfigureAwait(false) ?? [];

    /// <summary>A free guest id.</summary>
    public async Task<int> NextIdAsync(CancellationToken ct) =>
        int.Parse(await CallAsync(HttpMethod.Get, "cluster/nextid", null, ct).ConfigureAwait(false) ?? "0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Is <paramref name="vmId"/> free? (Proxmox answers 400 for a used id.)</summary>
    public async Task<bool> IsFreeIdAsync(int vmId, CancellationToken ct)
    {
        try { return await CallAsync(HttpMethod.Get, $"cluster/nextid?vmid={vmId}", null, ct).ConfigureAwait(false) is not null; }
        catch (PveApiException ex) when (ex.Status == HttpStatusCode.BadRequest) { return false; }
    }

    // ---- Lifecycle and tasks ----

    /// <summary>A power action; the task's UPID. <paramref name="timeoutSeconds"/>: how long shutdown and reboot wait, then (with <paramref name="forceStop"/>) stop.</summary>
    public Task<string> PowerAsync(PveGuest guest, PvePower action, CancellationToken ct, int? timeoutSeconds = null, bool forceStop = false)
    {
        List<KeyValuePair<string, string>> form = [];
        if (timeoutSeconds is { } t && action is PvePower.Shutdown or PvePower.Reboot) form.Add(P("timeout", t));
        if (forceStop && action == PvePower.Shutdown) form.Add(P("forceStop", true));
        return TaskAsync(HttpMethod.Post, $"{guest.Path}/status/{action.ToString().ToLowerInvariant()}", form, ct);
    }

    /// <summary>The node in a UPID ("UPID:pve:…").</summary>
    public static string NodeOf(string upid) => upid.Split(':') is { Length: > 2 } parts && parts[0] == "UPID" ? parts[1] : throw new ArgumentException($"\"{upid}\" isn't a task id.");

    public async Task<PveTaskStatus> TaskStatusAsync(string upid, CancellationToken ct) =>
        await GetAsync($"nodes/{E(TaskNode(upid))}/tasks/{E(upid)}/status", PveJsonContext.Default.PveDataPveTaskStatus, ct).ConfigureAwait(false) ?? new() { Upid = upid };

    /// <summary>A task's log from line <paramref name="start"/> (0-based): call again with start + lines read for a live tail.</summary>
    public async Task<PveLogLine[]> TaskLogAsync(string upid, int start, CancellationToken ct, int limit = 500) =>
        await GetAsync($"nodes/{E(TaskNode(upid))}/tasks/{E(upid)}/log?start={start}&limit={limit}", PveJsonContext.Default.PveDataPveLogLineArray, ct).ConfigureAwait(false) ?? [];

    /// <summary>Waits until the task has stopped; its final status (see <see cref="PveTaskStatus.Succeeded"/>).</summary>
    public async Task<PveTaskStatus> WaitForTaskAsync(string upid, CancellationToken ct, TimeSpan? poll = null)
    {
        var delay = TimeSpan.FromMilliseconds(250);
        while (true)
        {
            var status = await TaskStatusAsync(upid, ct).ConfigureAwait(false);
            if (!status.Running) return status;
            await Task.Delay(delay, ct).ConfigureAwait(false);
            delay = poll ?? TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 1000));
        }
    }

    /// <summary>Recent and running tasks of the cluster (a Backup Server's own), newest first.</summary>
    public async Task<PveTask[]> ClusterTasksAsync(CancellationToken ct) => Target.IsBackupServer
        ? await BackupServerTasksAsync(ct).ConfigureAwait(false)
        : await GetAsync("cluster/tasks", PveJsonContext.Default.PveDataPveTaskArray, ct).ConfigureAwait(false) ?? [];

    // ---- Configuration ----

    public async Task<PveGuestConfig> ConfigAsync(PveGuest guest, CancellationToken ct)
    {
        var data = await GetAsync($"{guest.Path}/config", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        Dictionary<string, string> all = new(StringComparer.Ordinal);
        if (data.ValueKind == JsonValueKind.Object)
            foreach (var p in data.EnumerateObject()) all[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText();
        string? S(string key) => all.GetValueOrDefault(key);
        int? I(string key) => S(key) is { } s && int.TryParse(s.AsSpan(s.StartsWith("current=", StringComparison.Ordinal) ? 8 : 0).TrimEnd(), out var n) ? n : null;
        return new(guest.Kind, S(guest.Kind == PveGuestKind.Qemu ? "name" : "hostname"), I("cores"), I("sockets"), I("memory"), S("description"), S("tags"),
            S("onboot") == "1", S("ostype"), S("digest"), all);
    }

    /// <summary>Changes a guest's configuration (applied now where it can be, else at the next start).</summary>
    public async Task UpdateConfigAsync(PveGuest guest, PveConfigUpdate update, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [];
        if (update.Name is { } name) form.Add(P(guest.Kind == PveGuestKind.Qemu ? "name" : "hostname", name));
        if (update.Cores is { } cores) form.Add(P("cores", cores));
        if (update.MemoryMiB is { } memory) form.Add(P("memory", memory));
        if (update.Description is { } description) form.Add(P("description", description));
        if (update.Tags is { } tags) form.Add(P("tags", tags));
        if (update.OnBoot is { } onboot) form.Add(P("onboot", onboot));
        foreach (var (k, v) in update.Other ?? new Dictionary<string, string>()) form.Add(P(k, v));
        if (update.Delete is { Count: > 0 } delete) form.Add(P("delete", string.Join(',', delete)));
        if (update.Digest is { } digest) form.Add(P("digest", digest));
        await CallAsync(HttpMethod.Put, $"{guest.Path}/config", form, ct).ConfigureAwait(false);
    }

    /// <summary>Grows a disk ("scsi0", "rootfs", "mp0") to <paramref name="size"/> ("50G") or by it ("+10G"); a UPID when Proxmox runs it as a task.</summary>
    public Task<string?> ResizeDiskAsync(PveGuest guest, string disk, string size, CancellationToken ct) =>
        CallAsync(HttpMethod.Put, $"{guest.Path}/resize", [P("disk", disk), P("size", size)], ct);

    /// <summary>A VM's or container's OS hint ("win11", "l26", "debian") as a <see cref="HostOs"/>: Windows VMs get remote desktop.</summary>
    public static HostOs? OsOf(string? osType) => osType switch
    {
        null or "" => null,
        "other" or "unmanaged" => HostOs.Other,
        "solaris" => HostOs.Other,
        _ when osType.StartsWith("win", StringComparison.Ordinal) || osType is "w2k" or "w2k3" or "w2k8" or "wxp" or "wvista" => HostOs.Windows,
        _ => HostOs.Linux, // l24, l26 and the container distributions (debian, ubuntu, alpine, centos…)
    };

    // ---- Snapshots ----

    public async Task<PveSnapshot[]> SnapshotsAsync(PveGuest guest, CancellationToken ct) =>
        await GetAsync($"{guest.Path}/snapshot", PveJsonContext.Default.PveDataPveSnapshotArray, ct).ConfigureAwait(false) ?? [];

    /// <summary>Takes a snapshot; <paramref name="withRam"/> (VMs) saves the running state too.</summary>
    public Task<string> CreateSnapshotAsync(PveGuest guest, string name, string? description, bool withRam, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("snapname", name)];
        if (description is { Length: > 0 }) form.Add(P("description", description));
        if (guest.Kind == PveGuestKind.Qemu) form.Add(P("vmstate", withRam));
        return TaskAsync(HttpMethod.Post, $"{guest.Path}/snapshot", form, ct);
    }

    public Task<string> RollbackSnapshotAsync(PveGuest guest, string name, CancellationToken ct, bool start = false) =>
        TaskAsync(HttpMethod.Post, $"{guest.Path}/snapshot/{E(name)}/rollback", start ? [P("start", true)] : null, ct);

    public Task<string> DeleteSnapshotAsync(PveGuest guest, string name, CancellationToken ct) =>
        TaskAsync(HttpMethod.Delete, $"{guest.Path}/snapshot/{E(name)}", null, ct);

    public async Task SetSnapshotDescriptionAsync(PveGuest guest, string name, string description, CancellationToken ct) =>
        await CallAsync(HttpMethod.Put, $"{guest.Path}/snapshot/{E(name)}/config", [P("description", description)], ct).ConfigureAwait(false);

    // ---- Storage: backups, ISOs, templates ----

    /// <summary>A storage's volumes: <paramref name="content"/> "backup", "iso", "vztmpl", "images" (null: all); <paramref name="vmId"/> narrows to a guest's.</summary>
    public async Task<PveVolume[]> ContentAsync(string node, string storage, string? content, CancellationToken ct, int? vmId = null) =>
        await GetAsync(Query($"nodes/{E(node)}/storage/{E(storage)}/content", ("content", content), ("vmid", vmId?.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            PveJsonContext.Default.PveDataPveVolumeArray, ct).ConfigureAwait(false) ?? [];

    /// <summary>A node's storages, with their space; <paramref name="content"/> narrows to those that hold it ("images", "rootdir", "iso", "vztmpl", "backup").</summary>
    public async Task<PveStorage[]> StoragesAsync(string node, CancellationToken ct, string? content = null) =>
        await GetAsync(Query($"nodes/{E(node)}/storage", ("content", content)), PveJsonContext.Default.PveDataPveStorageArray, ct).ConfigureAwait(false) ?? [];

    /// <summary>A node's network interfaces; <paramref name="type"/> "any_bridge" for the bridges a NIC can use.</summary>
    public async Task<PveNetwork[]> NetworkAsync(string node, CancellationToken ct, string? type = null) =>
        await GetAsync(Query($"nodes/{E(node)}/network", ("type", type)), PveJsonContext.Default.PveDataPveNetworkArray, ct).ConfigureAwait(false) ?? [];

    /// <summary>Backs a guest up now (vzdump) to <paramref name="storage"/>; <paramref name="mode"/> "snapshot", "suspend" or "stop".</summary>
    public Task<string> BackupNowAsync(PveGuest guest, string storage, CancellationToken ct, string mode = "snapshot", string compress = "zstd", string? notes = null)
    {
        List<KeyValuePair<string, string>> form = [P("vmid", guest.VmId), P("storage", storage), P("mode", mode), P("compress", compress)];
        if (notes is { Length: > 0 }) form.Add(P("notes-template", notes));
        return TaskAsync(HttpMethod.Post, $"nodes/{E(guest.Node)}/vzdump", form, ct);
    }

    /// <summary>Restores a backup volume as guest <paramref name="vmId"/>; <paramref name="force"/> overwrites an existing one.</summary>
    public Task<string> RestoreAsync(string node, PveGuestKind kind, int vmId, string volId, CancellationToken ct, string? storage = null, bool force = false, bool unique = false)
    {
        List<KeyValuePair<string, string>> form = [P("vmid", vmId), kind == PveGuestKind.Qemu ? P("archive", volId) : P("ostemplate", volId)];
        if (kind == PveGuestKind.Lxc) form.Add(P("restore", true));
        if (storage is { Length: > 0 }) form.Add(P("storage", storage));
        if (force) form.Add(P("force", true));
        if (unique) form.Add(P("unique", true));
        return TaskAsync(HttpMethod.Post, $"nodes/{E(node)}/{(kind == PveGuestKind.Qemu ? "qemu" : "lxc")}", form, ct);
    }

    /// <summary>Deletes a volume (a backup); a UPID when it runs as a task.</summary>
    public Task<string?> DeleteVolumeAsync(string node, string volId, CancellationToken ct) =>
        CallAsync(HttpMethod.Delete, $"nodes/{E(node)}/storage/{E(volId[..Math.Max(0, volId.IndexOf(':'))])}/content/{E(volId)}", null, ct);

    // ---- Create, clone, template, delete ----

    /// <summary>Clones a guest as <paramref name="newId"/>; a linked clone (not <paramref name="full"/>) only from a template.</summary>
    public Task<string> CloneAsync(PveGuest guest, int newId, string? name, CancellationToken ct, bool full = true, string? targetNode = null, string? storage = null)
    {
        List<KeyValuePair<string, string>> form = [P("newid", newId), P("full", full)];
        if (name is { Length: > 0 }) form.Add(P(guest.Kind == PveGuestKind.Qemu ? "name" : "hostname", name));
        if (targetNode is { Length: > 0 }) form.Add(P("target", targetNode));
        if (storage is { Length: > 0 } && full) form.Add(P("storage", storage));
        return TaskAsync(HttpMethod.Post, $"{guest.Path}/clone", form, ct);
    }

    /// <summary>Turns a stopped guest into a template; a UPID when it runs as a task.</summary>
    public Task<string?> ConvertToTemplateAsync(PveGuest guest, CancellationToken ct) => CallAsync(HttpMethod.Post, $"{guest.Path}/template", null, ct);

    public Task<string> CreateVmAsync(PveNewVm vm, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("vmid", vm.VmId), P("name", vm.Name), P("cores", vm.Cores), P("memory", vm.MemoryMiB), P("ostype", vm.OsType)];
        if (vm.Storage is { Length: > 0 } storage)
        {
            form.Add(P("scsihw", "virtio-scsi-single"));
            form.Add(P("scsi0", $"{storage}:{vm.DiskGiB}"));
        }
        if (vm.Iso is { Length: > 0 } iso) form.Add(P("ide2", $"{iso},media=cdrom"));
        if (vm.Bridge is { Length: > 0 } bridge) form.Add(P("net0", $"virtio,bridge={bridge}"));
        if (vm.Start) form.Add(P("start", true));
        return TaskAsync(HttpMethod.Post, $"nodes/{E(vm.Node)}/qemu", form, ct);
    }

    public Task<string> CreateLxcAsync(PveNewLxc lxc, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form =
        [
            P("vmid", lxc.VmId), P("hostname", lxc.Hostname), P("ostemplate", lxc.Template), P("cores", lxc.Cores), P("memory", lxc.MemoryMiB),
            P("rootfs", $"{lxc.Storage}:{lxc.DiskGiB}"), P("unprivileged", lxc.Unprivileged),
        ];
        if (lxc.Bridge is { Length: > 0 } bridge)
            form.Add(P("net0", lxc.Ip is { Length: > 0 } ip ? $"name=eth0,bridge={bridge},ip={ip}{(lxc.Gateway is { Length: > 0 } gw ? $",gw={gw}" : "")}" : $"name=eth0,bridge={bridge},ip=dhcp"));
        if (lxc.Password is { Length: > 0 } password) form.Add(P("password", password));
        if (lxc.SshPublicKeys is { Length: > 0 } keys) form.Add(P("ssh-public-keys", keys));
        if (lxc.Start) form.Add(P("start", true));
        return TaskAsync(HttpMethod.Post, $"nodes/{E(lxc.Node)}/lxc", form, ct);
    }

    /// <summary>Deletes a stopped guest; <paramref name="purge"/> also drops it from backup jobs, replication and HA, and deletes unreferenced disks.</summary>
    public Task<string> DeleteGuestAsync(PveGuest guest, CancellationToken ct, bool purge = true) =>
        TaskAsync(HttpMethod.Delete, purge ? $"{guest.Path}?purge=1&destroy-unreferenced-disks=1" : guest.Path, null, ct);

    // ---- Metrics ----

    public async Task<PveRrdPoint[]> NodeMetricsAsync(string node, PveTimeframe timeframe, CancellationToken ct) =>
        await GetAsync(Target.IsBackupServer ? $"nodes/localhost/rrd?timeframe={timeframe.ToString().ToLowerInvariant()}&cf=AVERAGE"
                : $"nodes/{E(node)}/rrddata?timeframe={timeframe.ToString().ToLowerInvariant()}&cf=AVERAGE", PveJsonContext.Default.PveDataPveRrdPointArray, ct)
            .ConfigureAwait(false) ?? [];

    public async Task<PveRrdPoint[]> GuestMetricsAsync(PveGuest guest, PveTimeframe timeframe, CancellationToken ct) =>
        await GetAsync($"{guest.Path}/rrddata?timeframe={timeframe.ToString().ToLowerInvariant()}&cf=AVERAGE", PveJsonContext.Default.PveDataPveRrdPointArray, ct)
            .ConfigureAwait(false) ?? [];

    // ---- Migration ----

    /// <summary>A VM's migration preconditions: allowed nodes, local disks and resources that block or slow it.</summary>
    public async Task<PveMigrateCheck> MigrateCheckAsync(PveGuest guest, CancellationToken ct, string? target = null) =>
        await GetAsync(Query($"{guest.Path}/migrate", ("target", target)), PveJsonContext.Default.PveDataPveMigrateCheck, ct).ConfigureAwait(false) ?? new();

    /// <summary>Moves a guest to <paramref name="target"/>: a running VM live, a running container by restarting it there.</summary>
    public Task<string> MigrateAsync(PveGuest guest, string target, CancellationToken ct, bool withLocalDisks = false, int? restartTimeoutSeconds = null)
    {
        List<KeyValuePair<string, string>> form = [P("target", target)];
        if (guest.Kind == PveGuestKind.Qemu)
        {
            form.Add(P("online", true));
            if (withLocalDisks) form.Add(P("with-local-disks", true));
        }
        else
        {
            form.Add(P("restart", true));
            if (restartTimeoutSeconds is { } t) form.Add(P("timeout", t));
        }
        return TaskAsync(HttpMethod.Post, $"{guest.Path}/migrate", form, ct);
    }

    // ---- Guest addresses ----

    /// <summary>A guest's interfaces and addresses: a VM's from its guest agent (empty when the agent isn't running or the VM is off), a container's from Proxmox.</summary>
    public async Task<PveNic[]> InterfacesAsync(PveGuest guest, CancellationToken ct)
    {
        JsonElement data;
        try
        {
            data = await GetAsync($"{guest.Path}/{(guest.Kind == PveGuestKind.Qemu ? "agent/network-get-interfaces" : "interfaces")}",
                PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        }
        catch (PveApiException ex) when ((int)ex.Status >= 500) { return []; } // "QEMU guest agent is not running", "VM 100 not running"
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("result", out var result)) data = result;
        if (data.ValueKind != JsonValueKind.Array) return [];
        List<PveNic> nics = [];
        foreach (var nic in data.EnumerateArray())
        {
            List<IPAddress> addresses = [];
            if (nic.TryGetProperty("ip-addresses", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var a in list.EnumerateArray())
                    if (a.TryGetProperty("ip-address", out var ip) && IPAddress.TryParse(ip.GetString(), out var parsed)) addresses.Add(parsed);
            foreach (var key in (string[])["inet", "inet6"])
                if (nic.TryGetProperty(key, out var cidr) && cidr.GetString() is { } text && IPAddress.TryParse(text.Split('/')[0], out var parsed) && !addresses.Contains(parsed))
                    addresses.Add(parsed);
            nics.Add(new(Text(nic, "name") ?? "", Text(nic, "hardware-address") ?? Text(nic, "hwaddr"), addresses));
        }
        return [.. nics];
    }

    static string? Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// The address to reach a guest at (SSH, remote desktop): IPv4 before IPv6, never loopback or link-local, a real NIC before a
    /// bridge or container network (docker0, br-…, veth…, virbr…); null when there is none.
    /// </summary>
    public static IPAddress? BestAddress(IEnumerable<PveNic> nics) => nics
        .SelectMany(n => n.Addresses.Select(a => (Nic: n.Name, Address: a)))
        .Where(x => !IPAddress.IsLoopback(x.Address) && !x.Address.IsIPv6LinkLocal && !x.Address.IsIPv6Multicast
            && !(x.Address.AddressFamily == AddressFamily.InterNetwork && x.Address.GetAddressBytes() is [169, 254, ..]))
        .OrderBy(x => x.Address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
        .ThenBy(x => IsVirtual(x.Nic) ? 1 : 0)
        .Select(x => x.Address)
        .FirstOrDefault();

    static bool IsVirtual(string nic) =>
        nic.StartsWith("docker", StringComparison.Ordinal) || nic.StartsWith("br-", StringComparison.Ordinal) || nic.StartsWith("veth", StringComparison.Ordinal)
        || nic.StartsWith("virbr", StringComparison.Ordinal) || nic.StartsWith("cni", StringComparison.Ordinal) || nic.StartsWith("flannel", StringComparison.Ordinal)
        || nic.Contains("Loopback", StringComparison.OrdinalIgnoreCase);

    /// <summary><see cref="BestAddress"/> of <see cref="InterfacesAsync"/>.</summary>
    public async Task<IPAddress?> GuestAddressAsync(PveGuest guest, CancellationToken ct) => BestAddress(await InterfacesAsync(guest, ct).ConfigureAwait(false));

    // ---- Consoles ----

    Uri SocketUri(string path, int port, string ticket) => new UriBuilder(new Uri(Target.ApiUrl, path + "/vncwebsocket"))
    {
        Scheme = Target.ApiUrl.Scheme == "https" ? "wss" : "ws",
        Port = Target.ApiUrl.Port,
        Query = $"port={port}&vncticket={E(ticket)}",
    }.Uri;

    /// <summary>A guest's graphical console: the websocket, the VNC password and what the socket needs (auth headers, the TLS check).</summary>
    public async Task<VncEndpoint> VncAsync(PveGuest guest, CancellationToken ct)
    {
        KeyValuePair<string, string>[] form = guest.Kind == PveGuestKind.Qemu ? [P("websocket", true), P("generate-password", true)] : [P("websocket", true)];
        var proxy = await WriteAsync(HttpMethod.Post, $"{guest.Path}/vncproxy", form, PveJsonContext.Default.PveDataPveProxyTicket, ct).ConfigureAwait(false);
        // A container's console (vncterm) takes the ticket as its password; a VM's the generated one (QEMU's VNC auth reads 8 characters).
        return new(SocketUri(guest.Path, proxy.Port, proxy.Ticket), proxy.Password ?? proxy.Ticket, await AuthHeadersAsync(ct).ConfigureAwait(false), CertificateCheck);
    }

    /// <summary>A text terminal over termproxy: a node's shell, a container's console, or a VM's serial port (it needs a serial0 device).</summary>
    public async Task<PveTermConnection> OpenTerminalAsync(PveTermTarget target, TerminalSize size, CancellationToken ct)
    {
        KeyValuePair<string, string>[] form = target.Kind == PveGuestKind.Qemu ? [P("serial", target.Serial)] : target.Command is { } cmd ? [P("cmd", cmd)] : [];
        var proxy = await WriteAsync(HttpMethod.Post, $"{target.Path}/termproxy", form, PveJsonContext.Default.PveDataPveProxyTicket, ct).ConfigureAwait(false);
        var ws = new ClientWebSocket();
        try
        {
            ws.Options.AddSubProtocol("binary");
            foreach (var (k, v) in await AuthHeadersAsync(ct).ConfigureAwait(false)) ws.Options.SetRequestHeader(k, v);
            ws.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => Check(cert, errors);
            ws.Options.KeepAliveInterval = TimeSpan.Zero; // termproxy has its own keep-alive ("2")
            try { await ws.ConnectAsync(SocketUri(target.Path, proxy.Port, proxy.Ticket), ct).ConfigureAwait(false); }
            catch (WebSocketException ex) when (ex.InnerException is HttpRequestException { InnerException: AuthenticationException }) { throw Rejected(ex); }
            return await PveTermConnection.StartAsync(ws, proxy.User ?? AuthUser, proxy.Ticket, size, ct).ConfigureAwait(false);
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }
}
