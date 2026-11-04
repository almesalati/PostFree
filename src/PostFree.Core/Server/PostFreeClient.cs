using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace PostFree.Core.Server;

/// <summary>
/// Thin typed client for the PostFree server. Tokens live in memory only; the access token is refreshed
/// when it is within a minute of expiry or a call returns 401. Failures throw <see cref="HttpRequestException"/>
/// with <see cref="HttpRequestException.StatusCode"/> set and the ProblemDetails title/detail as the message.
/// </summary>
public sealed partial class PostFreeClient(HttpClient http)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(1);

    string? _refreshToken;
    DateTimeOffset _expiresAt;

    /// <summary>Current bearer access token; also the password for git HTTPS (any username).</summary>
    public string AccessToken { get; private set; } = "";

    public bool IsLoggedIn => _refreshToken is not null;

    /// <summary>Current refresh token, for callers that persist the session across launches.</summary>
    public string? RefreshToken => _refreshToken;

    /// <summary>Resumes a persisted session; the next authenticated call refreshes the access token.</summary>
    public void Resume(string refreshToken) => (_refreshToken, AccessToken, _expiresAt) = (refreshToken, "", DateTimeOffset.UtcNow);

    public Uri GitUrl(Guid workspaceId) => new(http.BaseAddress!, $"git/{workspaceId}.git");

    /// <summary>Returns an access token valid for at least another minute, refreshing if needed.</summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken ct = default)
    {
        if (_refreshToken is not null && DateTimeOffset.UtcNow >= _expiresAt - RefreshSkew) await RefreshAsync(ct).ConfigureAwait(false);
        return AccessToken;
    }

    // Auth

    public async Task RegisterAsync(string email, string password, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Post, "auth/register", new Credentials(email, password), ct, auth: false).ConfigureAwait(false)).Dispose();

    public async Task<AuthTokens> LoginAsync(string email, string password, CancellationToken ct = default) =>
        Store(await ReadAsync<AuthTokens>(await SendAsync(HttpMethod.Post, "auth/login", new Credentials(email, password), ct, auth: false).ConfigureAwait(false), ct).ConfigureAwait(false));

    public async Task<AuthTokens> RefreshAsync(CancellationToken ct = default)
    {
        var refresh = _refreshToken ?? throw new InvalidOperationException("Not logged in.");
        return Store(await ReadAsync<AuthTokens>(await SendAsync(HttpMethod.Post, "auth/refresh", new RefreshRequest(refresh), ct, auth: false).ConfigureAwait(false), ct).ConfigureAwait(false));
    }

    public void Logout() => (_refreshToken, AccessToken) = (null, "");

    public Task<MeResponse> MeAsync(CancellationToken ct = default) => GetAsync<MeResponse>("me", ct);

    public Task<MeResponse> UpdateMeAsync(string? displayName, CancellationToken ct = default) =>
        CallAsync<MeResponse>(HttpMethod.Patch, "me", new UpdateMeRequest(displayName), ct);

    // Workspaces

    public Task<List<WorkspaceDto>> ListWorkspacesAsync(CancellationToken ct = default) => GetAsync<List<WorkspaceDto>>("workspaces", ct);

    public Task<WorkspaceDto> GetWorkspaceAsync(Guid id, CancellationToken ct = default) => GetAsync<WorkspaceDto>($"workspaces/{id}", ct);

    public Task<WorkspaceDto> CreateWorkspaceAsync(string name, CancellationToken ct = default) =>
        CallAsync<WorkspaceDto>(HttpMethod.Post, "workspaces", new WorkspaceNameRequest(name), ct);

    public Task<WorkspaceDto> RenameWorkspaceAsync(Guid id, string name, CancellationToken ct = default) =>
        CallAsync<WorkspaceDto>(HttpMethod.Patch, $"workspaces/{id}", new WorkspaceNameRequest(name), ct);

    public Task DeleteWorkspaceAsync(Guid id, CancellationToken ct = default) => CallAsync(HttpMethod.Delete, $"workspaces/{id}", null, ct);

    // Members

    public Task<List<MemberDto>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) =>
        GetAsync<List<MemberDto>>($"workspaces/{workspaceId}/members", ct);

    public Task SetMemberRoleAsync(Guid workspaceId, string userId, WorkspaceRole role, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Put, $"workspaces/{workspaceId}/members/{Uri.EscapeDataString(userId)}", new RoleRequest(role), ct);

    /// <summary>Removes a member (Owner), or leaves the workspace when <paramref name="userId"/> is yourself.</summary>
    public Task RemoveMemberAsync(Guid workspaceId, string userId, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Delete, $"workspaces/{workspaceId}/members/{Uri.EscapeDataString(userId)}", null, ct);

    // Invites

    public Task<InviteDto> CreateInviteAsync(Guid workspaceId, WorkspaceRole role, CancellationToken ct = default) =>
        CallAsync<InviteDto>(HttpMethod.Post, $"workspaces/{workspaceId}/invites", new RoleRequest(role), ct);

    public Task<List<InviteDto>> ListInvitesAsync(Guid workspaceId, CancellationToken ct = default) =>
        GetAsync<List<InviteDto>>($"workspaces/{workspaceId}/invites", ct);

    public Task RevokeInviteAsync(Guid workspaceId, string code, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Delete, $"workspaces/{workspaceId}/invites/{Uri.EscapeDataString(code)}", null, ct);

    public Task<WorkspaceDto> RedeemInviteAsync(string code, CancellationToken ct = default) =>
        CallAsync<WorkspaceDto>(HttpMethod.Post, $"invites/{Uri.EscapeDataString(code)}/redeem", null, ct);

    // Hosted mocks

    /// <summary>Base URL of a collection's hosted mock; append the request path.</summary>
    public Uri MockUrl(Guid workspaceId, Guid collectionId) => new(http.BaseAddress!, $"mock/{workspaceId}/{collectionId}/");

    public Task<MockSettingsDto> GetMockSettingsAsync(Guid workspaceId, Guid collectionId, CancellationToken ct = default) =>
        GetAsync<MockSettingsDto>($"workspaces/{workspaceId}/mocks/{collectionId}", ct);

    public Task<MockSettingsDto> SetMockSettingsAsync(Guid workspaceId, Guid collectionId, bool isPublic, bool enabled, CancellationToken ct = default) =>
        CallAsync<MockSettingsDto>(HttpMethod.Put, $"workspaces/{workspaceId}/mocks/{collectionId}", new MockSettingsRequest(isPublic, enabled), ct);

    // Monitors

    /// <summary>Newest first; all monitors of the workspace unless <paramref name="monitorId"/> is set.</summary>
    public Task<List<MonitorRunDto>> ListMonitorRunsAsync(Guid workspaceId, Guid? monitorId = null, int take = 20, CancellationToken ct = default) =>
        GetAsync<List<MonitorRunDto>>($"workspaces/{workspaceId}/monitors/runs?take={take}{(monitorId is { } m ? $"&monitorId={m}" : "")}", ct);

    /// <summary>Runs a monitor (as pushed to the server) now and returns the persisted run.</summary>
    public Task<MonitorRunDto> RunMonitorAsync(Guid workspaceId, Guid monitorId, CancellationToken ct = default) =>
        CallAsync<MonitorRunDto>(HttpMethod.Post, $"workspaces/{workspaceId}/monitors/{monitorId}/run", null, ct);

    // Server administration (403 unless the signed-in user is an admin)

    public Task<ServerStatsDto> AdminStatsAsync(CancellationToken ct = default) => GetAsync<ServerStatsDto>("admin/stats", ct);

    public Task<AdminUserPage> AdminListUsersAsync(string? search = null, int skip = 0, int take = 50, CancellationToken ct = default) =>
        GetAsync<AdminUserPage>($"admin/users?search={Uri.EscapeDataString(search ?? "")}&skip={skip}&take={take}", ct);

    public Task<AdminUserDto> AdminCreateUserAsync(CreateUserRequest request, CancellationToken ct = default) =>
        CallAsync<AdminUserDto>(HttpMethod.Post, "admin/users", request, ct);

    public Task<AdminUserDto> AdminUpdateUserAsync(string userId, UpdateUserRequest request, CancellationToken ct = default) =>
        CallAsync<AdminUserDto>(HttpMethod.Patch, $"admin/users/{Uri.EscapeDataString(userId)}", request, ct);

    public Task AdminResetPasswordAsync(string userId, string newPassword, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Post, $"admin/users/{Uri.EscapeDataString(userId)}/password", new ResetPasswordRequest(newPassword), ct);

    public Task AdminDeleteUserAsync(string userId, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Delete, $"admin/users/{Uri.EscapeDataString(userId)}", null, ct);

    public Task<List<AdminWorkspaceDto>> AdminListWorkspacesAsync(CancellationToken ct = default) =>
        GetAsync<List<AdminWorkspaceDto>>("admin/workspaces", ct);

    public Task<List<MemberDto>> AdminListMembersAsync(Guid workspaceId, CancellationToken ct = default) =>
        GetAsync<List<MemberDto>>($"admin/workspaces/{workspaceId}/members", ct);

    public Task AdminAddMemberAsync(Guid workspaceId, string email, WorkspaceRole role, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Post, $"admin/workspaces/{workspaceId}/members", new AdminAddMemberRequest(email, role), ct);

    public Task AdminSetMemberRoleAsync(Guid workspaceId, string userId, WorkspaceRole role, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Put, $"admin/workspaces/{workspaceId}/members/{Uri.EscapeDataString(userId)}", new RoleRequest(role), ct);

    public Task AdminRemoveMemberAsync(Guid workspaceId, string userId, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Delete, $"admin/workspaces/{workspaceId}/members/{Uri.EscapeDataString(userId)}", null, ct);

    public Task AdminDeleteWorkspaceAsync(Guid workspaceId, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Delete, $"admin/workspaces/{workspaceId}", null, ct);

    public Task<ServerSettingsDto> AdminGetSettingsAsync(CancellationToken ct = default) => GetAsync<ServerSettingsDto>("admin/settings", ct);

    public Task<ServerSettingsDto> AdminSetSettingsAsync(ServerSettingsDto settings, CancellationToken ct = default) =>
        CallAsync<ServerSettingsDto>(HttpMethod.Put, "admin/settings", settings, ct);

    /// <summary>Server log, newest <paramref name="take"/> matches (oldest first); <paramref name="level"/> is the minimum level.</summary>
    public Task<ServerLogPage> AdminLogsAsync(
        ServerLogLevel? level = null, string? category = null, string? search = null, DateTimeOffset? since = null,
        long? afterId = null, long? beforeId = null, int take = 200, CancellationToken ct = default)
    {
        var q = new List<string> { $"take={take}" };
        if (level is { } l) q.Add($"level={l}");
        if (!string.IsNullOrWhiteSpace(category)) q.Add($"category={Uri.EscapeDataString(category)}");
        if (!string.IsNullOrWhiteSpace(search)) q.Add($"search={Uri.EscapeDataString(search)}");
        if (since is { } s) q.Add($"since={Uri.EscapeDataString(s.ToString("O"))}");
        if (afterId is { } a) q.Add($"afterId={a}");
        if (beforeId is { } b) q.Add($"beforeId={b}");
        return GetAsync<ServerLogPage>($"admin/logs?{string.Join('&', q)}", ct);
    }

    /// <summary>A folder of the server's data root (<c>""</c>: the roots, <c>repos/{id}.git</c>, ...).</summary>
    public Task<AdminDirectoryDto> AdminListFilesAsync(string path, CancellationToken ct = default) =>
        GetAsync<AdminDirectoryDto>($"admin/files?path={Uri.EscapeDataString(path)}", ct);

    public Task<AdminFileContentDto> AdminFileContentAsync(string path, CancellationToken ct = default) =>
        GetAsync<AdminFileContentDto>($"admin/files/content?path={Uri.EscapeDataString(path)}", ct);

    /// <summary>Streams a data file into <paramref name="destination"/>.</summary>
    public async Task AdminDownloadFileAsync(string path, Stream destination, CancellationToken ct = default)
    {
        using var res = await SendAsync(HttpMethod.Get, $"admin/files/download?path={Uri.EscapeDataString(path)}", null, ct,
            completion: HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        await res.Content.CopyToAsync(destination, ct).ConfigureAwait(false);
    }

    public Task<ServerHealthDto> AdminHealthAsync(CancellationToken ct = default) => GetAsync<ServerHealthDto>("admin/health", ct);

    public Task<List<AdminConnectionDto>> AdminConnectionsAsync(CancellationToken ct = default) =>
        GetAsync<List<AdminConnectionDto>>("admin/connections", ct);

    public Task<AdminRepoInfoDto> AdminRepoInfoAsync(Guid workspaceId, CancellationToken ct = default) =>
        GetAsync<AdminRepoInfoDto>($"admin/workspaces/{workspaceId}/repo", ct);

    /// <summary>Runs <c>git gc</c> on the workspace repo and returns its repo info afterwards.</summary>
    public Task<AdminRepoInfoDto> AdminGcAsync(Guid workspaceId, CancellationToken ct = default) =>
        CallAsync<AdminRepoInfoDto>(HttpMethod.Post, $"admin/workspaces/{workspaceId}/gc", null, ct);

    // Plumbing

    AuthTokens Store(AuthTokens t)
    {
        (AccessToken, _refreshToken, _expiresAt) = (t.AccessToken, t.RefreshToken, DateTimeOffset.UtcNow.AddSeconds(t.ExpiresIn));
        return t;
    }

    Task<T> GetAsync<T>(string url, CancellationToken ct) => CallAsync<T>(HttpMethod.Get, url, null, ct);

    async Task<T> CallAsync<T>(HttpMethod method, string url, object? body, CancellationToken ct) =>
        await ReadAsync<T>(await SendAsync(method, url, body, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    async Task CallAsync(HttpMethod method, string url, object? body, CancellationToken ct) =>
        (await SendAsync(method, url, body, ct).ConfigureAwait(false)).Dispose();

    static async Task<T> ReadAsync<T>(HttpResponseMessage res, CancellationToken ct)
    {
        using (res) return (await res.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false))!;
    }

    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body, CancellationToken ct, bool auth = true,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        if (auth) await GetAccessTokenAsync(ct).ConfigureAwait(false);
        var res = await http.SendAsync(Build(), completion, ct).ConfigureAwait(false);
        if (auth && res.StatusCode == HttpStatusCode.Unauthorized && _refreshToken is not null)
        {
            res.Dispose();
            await RefreshAsync(ct).ConfigureAwait(false);
            res = await http.SendAsync(Build(), completion, ct).ConfigureAwait(false);
        }
        if (res.IsSuccessStatusCode) return res;

        using (res) throw new HttpRequestException(await DescribeAsync(res, ct).ConfigureAwait(false), null, res.StatusCode);

        HttpRequestMessage Build()
        {
            var req = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body, options: Json) };
            if (auth && AccessToken.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
            return req;
        }
    }

    static async Task<string> DescribeAsync(HttpResponseMessage res, CancellationToken ct)
    {
        var status = $"{(int)res.StatusCode} {res.ReasonPhrase}";
        try
        {
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var p = doc.RootElement;
            string? Get(string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var errors = p.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Object
                ? string.Join("; ", e.EnumerateObject().SelectMany(x => x.Value.EnumerateArray().Select(m => m.GetString())))
                : null;
            return string.Join(": ", new[] { status, Get("title"), Get("detail"), errors }.Where(s => !string.IsNullOrEmpty(s)));
        }
        catch (JsonException)
        {
            return status;
        }
    }
}
