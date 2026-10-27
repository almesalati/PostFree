using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using PostFree.Core.Server;

namespace PostFree.Server.Tests;

/// <summary>Each test runs its own server on its own database: an admin flips server-wide state (registration mode).</summary>
public sealed class AdminTests(ServerFixture server)
{
    const string AdminPassword = "Adm1n!Passw0rd";
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<HttpStatusCode?> StatusOf(Func<Task> call) =>
        (await Assert.ThrowsAsync<HttpRequestException>(call)).StatusCode;

    static string NewEmail() => $"{Guid.NewGuid():N}@test.local";
    static string NewDatabase() => $"admin_{Guid.NewGuid():N}";

    WebApplicationFactory<Program> Start(string database, string email, string password, bool reset = false) =>
        server.StartServer(database, ("Admin:Email", email), ("Admin:Password", password), ("Admin:ResetPassword", reset ? "true" : null));

    static PostFreeClient Client(WebApplicationFactory<Program> host) => new(new HttpClient { BaseAddress = host.ClientOptions.BaseAddress });

    static async Task<PostFreeClient> LoginAsync(WebApplicationFactory<Program> host, string email, string password)
    {
        var client = Client(host);
        await client.LoginAsync(email, password, Ct);
        return client;
    }

    /// <summary>A server with a bootstrapped admin (registration AdminOnly), the admin's client and a fresh user the admin created.</summary>
    async Task<(WebApplicationFactory<Program> Host, PostFreeClient Admin, PostFreeClient User, AdminUserDto UserDto)> StartWithUserAsync()
    {
        var email = NewEmail();
        var host = Start(NewDatabase(), email, AdminPassword);
        var admin = await LoginAsync(host, email, AdminPassword);
        var userDto = await admin.AdminCreateUserAsync(new CreateUserRequest(NewEmail(), ServerFixture.Password, "Bob", false), Ct);
        return (host, admin, await LoginAsync(host, userDto.Email, ServerFixture.Password), userDto);
    }

    [Fact]
    public async Task Bootstrap_IsIdempotent_KeepsPassword_ResetOnlyWhenAsked_RejectsBadPassword()
    {
        var db = NewDatabase();
        var email = NewEmail();
        const string other = "0ther!Passw0rd";

        await using (var first = Start(db, email, AdminPassword))
        {
            var admin = await LoginAsync(first, email, AdminPassword);
            Assert.True((await admin.MeAsync(Ct)).IsAdmin);
            Assert.Equal(RegistrationMode.AdminOnly, (await admin.AdminGetSettingsAsync(Ct)).Registration);
        }

        await using (var second = Start(db, email, other))
        {
            var admin = await LoginAsync(second, email, AdminPassword); // existing password kept
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusOf(() => Client(second).LoginAsync(email, other, Ct)));
            var stats = await admin.AdminStatsAsync(Ct);
            Assert.Equal((1, 1), (stats.Users, stats.Admins));
        }

        await using (var third = Start(db, email, other, reset: true))
            Assert.True((await (await LoginAsync(third, email, other)).MeAsync(Ct)).IsAdmin);

        var ex = Assert.ThrowsAny<Exception>(() => Start(NewDatabase(), NewEmail(), "weakpw"));
        Assert.Contains("Admin bootstrap failed", ex.ToString());
        Assert.DoesNotContain("weakpw", ex.ToString());
    }

    [Fact]
    public async Task AdminOnly_BlocksRegister_UntilAdminOpensIt()
    {
        var (host, admin, _, _) = await StartWithUserAsync();
        await using var hostLifetime = host;

        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => Client(host).RegisterAsync(NewEmail(), ServerFixture.Password, Ct)));

        Assert.Equal(RegistrationMode.Open, (await admin.AdminSetSettingsAsync(new(RegistrationMode.Open), Ct)).Registration);
        await Client(host).RegisterAsync(NewEmail(), ServerFixture.Password, Ct);
    }

    [Fact]
    public async Task NonAdmin_IsForbidden_Anonymous_IsUnauthorized()
    {
        var (host, _, user, _) = await StartWithUserAsync();
        await using var hostLifetime = host;

        Assert.False((await user.MeAsync(Ct)).IsAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.AdminStatsAsync(Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.AdminListUsersAsync(ct: Ct)));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusOf(() => Client(host).AdminStatsAsync(Ct)));
    }

    [Fact]
    public async Task Guards_SelfAndLastAdmin_SoleOwner()
    {
        var (host, admin, user, userDto) = await StartWithUserAsync();
        await using var hostLifetime = host;
        var adminId = (await admin.MeAsync(Ct)).Id;

        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => admin.AdminUpdateUserAsync(adminId, new(null, false, null), Ct)));
        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => admin.AdminUpdateUserAsync(adminId, new(null, null, true), Ct)));
        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => admin.AdminDeleteUserAsync(adminId, Ct)));

        // A second admin can demote the first, who loses access at once; the second is now the last admin.
        var second = await admin.AdminCreateUserAsync(new CreateUserRequest(NewEmail(), ServerFixture.Password, null, true), Ct);
        var secondClient = await LoginAsync(host, second.Email, ServerFixture.Password);
        Assert.False((await secondClient.AdminUpdateUserAsync(adminId, new(null, false, null), Ct)).IsAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => admin.AdminStatsAsync(Ct)));
        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => secondClient.AdminUpdateUserAsync(second.Id, new(null, false, null), Ct)));

        // Deleting the sole owner of a workspace is refused and names the workspace.
        var ws = await user.CreateWorkspaceAsync("Only mine", Ct);
        var conflict = await Assert.ThrowsAsync<HttpRequestException>(() => secondClient.AdminDeleteUserAsync(userDto.Id, Ct));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains("Only mine", conflict.Message);
        await secondClient.AdminDeleteWorkspaceAsync(ws.Id, Ct);
        await secondClient.AdminDeleteUserAsync(userDto.Id, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusOf(() => Client(host).LoginAsync(userDto.Email, ServerFixture.Password, Ct)));
    }

    [Fact]
    public async Task DisabledUser_IsRejected_OnApiRefreshLoginGitAndHub()
    {
        var (host, admin, user, userDto) = await StartWithUserAsync();
        await using var hostLifetime = host;
        var ws = await user.CreateWorkspaceAsync("Git", Ct);
        using var http = new HttpClient { BaseAddress = host.ClientOptions.BaseAddress };
        async Task<HttpStatusCode> GitStatus()
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"git/{ws.Id}.git/info/refs?service=git-upload-pack");
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"postfree:{user.AccessToken}")));
            using var res = await http.SendAsync(req, Ct);
            return res.StatusCode;
        }
        Assert.Equal(HttpStatusCode.OK, await GitStatus());
        await using var hub = new RealtimeClient(host.ClientOptions.BaseAddress, () => Task.FromResult<string?>(user.AccessToken));
        await hub.StartAsync(Ct);

        Assert.True((await admin.AdminUpdateUserAsync(userDto.Id, new(null, null, true), Ct)).IsDisabled);

        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.MeAsync(Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await GitStatus());
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusOf(() => user.RefreshAsync(Ct)));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusOf(() => Client(host).LoginAsync(userDto.Email, ServerFixture.Password, Ct)));
        var wait = Stopwatch.StartNew();
        while (hub.State == HubConnectionState.Connected && wait.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50, Ct);
        Assert.NotEqual(HubConnectionState.Connected, hub.State);
        Assert.Equal(1, (await admin.AdminStatsAsync(Ct)).DisabledUsers);

        Assert.False((await admin.AdminUpdateUserAsync(userDto.Id, new(null, null, false), Ct)).IsDisabled);
        await LoginAsync(host, userDto.Email, ServerFixture.Password);
    }

    [Fact]
    public async Task Contract_RoundTrip()
    {
        var (host, admin, user, userDto) = await StartWithUserAsync();
        await using var hostLifetime = host;
        var ws = await user.CreateWorkspaceAsync("Team", Ct);

        var page = await admin.AdminListUsersAsync("BOB", 0, 10, Ct);
        Assert.Equal(1, page.Total);
        Assert.Equal((userDto.Id, false, false, 1), (page.Items[0].Id, page.Items[0].IsAdmin, page.Items[0].IsDisabled, page.Items[0].WorkspaceCount));
        Assert.NotNull(page.Items[0].LastSeenAt);
        Assert.Equal(2, (await admin.AdminListUsersAsync(ct: Ct)).Total);
        Assert.Equal(HttpStatusCode.BadRequest, await StatusOf(() => admin.AdminListUsersAsync(take: 0, ct: Ct)));
        Assert.Equal("Robert", (await admin.AdminUpdateUserAsync(userDto.Id, new("Robert", null, null), Ct)).DisplayName);

        await admin.AdminResetPasswordAsync(userDto.Id, "N3w!Passw0rd", Ct);
        await LoginAsync(host, userDto.Email, "N3w!Passw0rd");
        Assert.Equal(HttpStatusCode.BadRequest, await StatusOf(() => admin.AdminResetPasswordAsync(userDto.Id, "weak", Ct)));

        var listed = Assert.Single(await admin.AdminListWorkspacesAsync(Ct));
        Assert.Equal((ws.Id, "Team", userDto.Email, 1), (listed.Id, listed.Name, listed.OwnerEmail, listed.MemberCount));
        Assert.True(listed.RepoSizeBytes > 0);

        var third = await admin.AdminCreateUserAsync(new CreateUserRequest(NewEmail(), ServerFixture.Password, null, false), Ct);
        await admin.AdminAddMemberAsync(ws.Id, third.Email.ToUpperInvariant(), WorkspaceRole.Viewer, Ct);
        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => admin.AdminAddMemberAsync(ws.Id, third.Email, WorkspaceRole.Editor, Ct)));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => admin.AdminAddMemberAsync(ws.Id, NewEmail(), WorkspaceRole.Editor, Ct)));
        await admin.AdminSetMemberRoleAsync(ws.Id, third.Id, WorkspaceRole.Owner, Ct);
        Assert.Contains(await admin.AdminListMembersAsync(ws.Id, Ct), m => m.UserId == third.Id && m.Role == WorkspaceRole.Owner);
        await admin.AdminRemoveMemberAsync(ws.Id, third.Id, Ct);
        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => admin.AdminRemoveMemberAsync(ws.Id, userDto.Id, Ct)));

        var stats = await admin.AdminStatsAsync(Ct);
        Assert.Equal((3, 1, 0, 1, 0), (stats.Users, stats.Admins, stats.DisabledUsers, stats.Workspaces, stats.PublicMocks));
        Assert.False(string.IsNullOrEmpty(stats.Version));

        await admin.AdminDeleteWorkspaceAsync(ws.Id, Ct);
        Assert.Empty(await admin.AdminListWorkspacesAsync(Ct));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => user.GetWorkspaceAsync(ws.Id, Ct)));
        await admin.AdminDeleteUserAsync(third.Id, Ct);
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => admin.AdminDeleteUserAsync(third.Id, Ct)));
    }
}
