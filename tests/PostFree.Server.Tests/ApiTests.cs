using System.Net;
using Microsoft.EntityFrameworkCore;
using PostFree.Core.Server;

namespace PostFree.Server.Tests;

public sealed class ApiTests(ServerFixture server)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<HttpStatusCode?> StatusOf(Func<Task> call) =>
        (await Assert.ThrowsAsync<HttpRequestException>(call)).StatusCode;

    [Fact]
    public async Task Register_Login_Me_ReturnsProfile()
    {
        var client = server.CreateClient();
        var email = $"{Guid.NewGuid():N}@test.local";

        await client.RegisterAsync(email, ServerFixture.Password, Ct);
        var tokens = await client.LoginAsync(email, ServerFixture.Password, Ct);
        var me = await client.MeAsync(Ct);
        var renamed = await client.UpdateMeAsync("Ada", Ct);
        await client.RefreshAsync(Ct);

        Assert.Equal("Bearer", tokens.TokenType);
        Assert.Equal(email, me.Email);
        Assert.Equal("Ada", renamed.DisplayName);
        Assert.Equal("Ada", (await client.MeAsync(Ct)).DisplayName);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusOf(() => server.CreateClient().MeAsync(Ct)));
    }

    [Fact]
    public async Task CreateWorkspace_MakesCreatorOwner_AndInitsBareRepo()
    {
        var owner = await server.NewUserAsync();

        var ws = await owner.CreateWorkspaceAsync("Team API", Ct);
        var renamed = await owner.RenameWorkspaceAsync(ws.Id, "Renamed", Ct);
        var repo = Path.Combine(server.ReposPath, $"{ws.Id}.git");

        Assert.Equal(WorkspaceRole.Owner, ws.Role);
        Assert.Contains(await owner.ListWorkspacesAsync(Ct), w => w.Id == ws.Id && w.Role == WorkspaceRole.Owner);
        Assert.Equal("Renamed", renamed.Name);
        Assert.True(File.Exists(Path.Combine(repo, "HEAD")));

        await owner.DeleteWorkspaceAsync(ws.Id, Ct);
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => owner.GetWorkspaceAsync(ws.Id, Ct)));
        Assert.False(Directory.Exists(repo));
    }

    [Fact]
    public async Task NonMember_GetsNotFound()
    {
        var owner = await server.NewUserAsync();
        var stranger = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Private", Ct);

        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => stranger.GetWorkspaceAsync(ws.Id, Ct)));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => stranger.ListMembersAsync(ws.Id, Ct)));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => stranger.RenameWorkspaceAsync(ws.Id, "x", Ct)));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => stranger.CreateInviteAsync(ws.Id, WorkspaceRole.Owner, Ct)));
        Assert.DoesNotContain(await stranger.ListWorkspacesAsync(Ct), w => w.Id == ws.Id);
    }

    [Fact]
    public async Task Invite_RedeemedBySecondUser_AppliesRole()
    {
        var owner = await server.NewUserAsync();
        var editor = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Shared", Ct);

        var invite = await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Editor, Ct);
        var joined = await editor.RedeemInviteAsync(invite.Code, Ct);

        Assert.True(invite.Code.Length >= 22); // >= 128 bits of base64url
        Assert.InRange(invite.ExpiresAt, DateTimeOffset.UtcNow.AddDays(6.9), DateTimeOffset.UtcNow.AddDays(7.1));
        Assert.Equal(WorkspaceRole.Editor, joined.Role);
        var editorId = (await editor.MeAsync(Ct)).Id;
        var members = await editor.ListMembersAsync(ws.Id, Ct);
        Assert.Equal(2, members.Count);
        Assert.Contains(members, m => m.UserId == editorId && m.Role == WorkspaceRole.Editor);
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => editor.CreateInviteAsync(ws.Id, WorkspaceRole.Owner, Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => editor.ListInvitesAsync(ws.Id, Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => editor.RenameWorkspaceAsync(ws.Id, "x", Ct)));
    }

    [Fact]
    public async Task Invite_IsSingleUse_ExpiryEnforced_RevokeWorks()
    {
        var owner = await server.NewUserAsync();
        var first = await server.NewUserAsync();
        var second = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Invites", Ct);

        var used = await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Viewer, Ct);
        await first.RedeemInviteAsync(used.Code, Ct);
        Assert.Equal(HttpStatusCode.Gone, await StatusOf(() => second.RedeemInviteAsync(used.Code, Ct)));

        var expired = await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Viewer, Ct);
        await server.WithDbAsync(db => db.Invites.Where(i => i.Code == expired.Code)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)), Ct));
        Assert.Equal(HttpStatusCode.Gone, await StatusOf(() => second.RedeemInviteAsync(expired.Code, Ct)));

        var revoked = await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Viewer, Ct);
        Assert.Equal(3, (await owner.ListInvitesAsync(ws.Id, Ct)).Count);
        await owner.RevokeInviteAsync(ws.Id, revoked.Code, Ct);
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => second.RedeemInviteAsync(revoked.Code, Ct)));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => second.GetWorkspaceAsync(ws.Id, Ct)));
    }

    [Fact]
    public async Task LastOwner_CannotLeaveOrBeDemoted()
    {
        var owner = await server.NewUserAsync();
        var other = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Owned", Ct);
        var ownerId = (await owner.MeAsync(Ct)).Id;
        var otherId = (await other.MeAsync(Ct)).Id;
        await other.RedeemInviteAsync((await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Viewer, Ct)).Code, Ct);

        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => owner.RemoveMemberAsync(ws.Id, ownerId, Ct)));
        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => owner.SetMemberRoleAsync(ws.Id, ownerId, WorkspaceRole.Editor, Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => other.SetMemberRoleAsync(ws.Id, otherId, WorkspaceRole.Owner, Ct)));

        await owner.SetMemberRoleAsync(ws.Id, otherId, WorkspaceRole.Owner, Ct);
        await owner.RemoveMemberAsync(ws.Id, ownerId, Ct);

        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => owner.GetWorkspaceAsync(ws.Id, Ct)));
        Assert.Equal(WorkspaceRole.Owner, (await other.GetWorkspaceAsync(ws.Id, Ct)).Role);
    }
}
