using System.Diagnostics;
using System.IO.Compression;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;
using PostFree.Server.Features.Realtime;

namespace PostFree.Server.Features.Git;

/// <summary>Git smart-HTTP: proxies <c>/git/{id}.git/...</c> to <c>git http-backend</c> run as a CGI process.</summary>
public sealed class GitEndpoints : IEndpointGroup
{
    public void Map(IEndpointRouteBuilder app) =>
        app.MapMethods("/git/{workspaceId:guid}.git/{**path}", [HttpMethods.Get, HttpMethods.Post], Proxy)
            .RequireAuthorization(p => p.AddAuthenticationSchemes(GitBasicHandler.SchemeName).RequireAuthenticatedUser())
            .ExcludeFromDescription();

    static async Task<Results<EmptyHttpResult, NotFound, ProblemHttpResult>> Proxy(
        Guid workspaceId, string? path, HttpContext ctx, ClaimsPrincipal user, AppDbContext db,
        IOptions<StorageOptions> storage, WorkspaceMirrors mirrors, IHubContext<WorkspaceHub> hub, IConfiguration config,
        ILogger<GitEndpoints> log, CancellationToken ct)
    {
        var userId = user.Id();
        var role = await db.RoleOfAsync(workspaceId, userId, ct);
        if (role is null) return TypedResults.NotFound();
        var push = path == "git-receive-pack" || ctx.Request.Query["service"] == "git-receive-pack";
        if (push && role < WorkspaceRole.Editor) return Problems.Forbidden("Viewers can't push.");

        var psi = new ProcessStartInfo(config["Git:Executable"] ?? "git", "http-backend")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        var env = psi.Environment;
        env["GIT_PROJECT_ROOT"] = storage.Value.ReposRoot;
        env["GIT_HTTP_EXPORT_ALL"] = "1";
        // History is append-only for every repo (old ones too, hence env, not repo config): no force pushes, no deleting main.
        env["GIT_CONFIG_COUNT"] = "2";
        (env["GIT_CONFIG_KEY_0"], env["GIT_CONFIG_VALUE_0"]) = ("receive.denyNonFastForwards", "true");
        (env["GIT_CONFIG_KEY_1"], env["GIT_CONFIG_VALUE_1"]) = ("receive.denyDeletes", "true");
        env["PATH_INFO"] = $"/{workspaceId}.git/{path}";
        env["REQUEST_METHOD"] = ctx.Request.Method;
        env["QUERY_STRING"] = ctx.Request.QueryString.Value?.TrimStart('?') ?? "";
        env["CONTENT_TYPE"] = ctx.Request.ContentType ?? "";
        env["REMOTE_USER"] = userId;
        env["REMOTE_ADDR"] = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
        if (ctx.Request.Headers["Git-Protocol"].ToString() is { Length: > 0 } protocol) env["HTTP_GIT_PROTOCOL"] = protocol;

        // NOTE: pushes are unbounded (Kestrel's 30 MB default would break big pushes); add a configurable cap if abused.
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;

        using var git = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git http-backend.");
        await using var kill = ct.Register(() => { try { git.Kill(); } catch (InvalidOperationException) { } });
        var stderr = git.StandardError.ReadToEndAsync(ct);

        // NOTE: request and response are streamed end to end, never buffered, so pack size doesn't cost memory.
        var stdin = PumpRequestAsync(ctx.Request, git.StandardInput.BaseStream, ct);

        var stdout = new BufferedStream(git.StandardOutput.BaseStream);
        var status = StatusCodes.Status200OK;
        while (await ReadLineAsync(stdout, ct) is { Length: > 0 } line)
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var (name, value) = (line[..colon].Trim(), line[(colon + 1)..].Trim());
            if (name.Equals("Status", StringComparison.OrdinalIgnoreCase)) status = int.Parse(value.AsSpan(0, 3));
            else ctx.Response.Headers[name] = value;
        }
        ctx.Response.StatusCode = status;
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await stdout.CopyToAsync(ctx.Response.Body, ct);

        await stdin;
        await git.WaitForExitAsync(ct);
        if (await stderr is { Length: > 0 } err) log.LogWarning("git http-backend {Path}: {Error}", path, err.Trim());

        if (path == "git-receive-pack" && git.ExitCode == 0 && status == StatusCodes.Status200OK)
        {
            // Tell open clients to pull now instead of at their next auto-sync.
            if (Repos.Tip(storage.Value.RepoPath(workspaceId)) is { } sha)
                await hub.Clients.Group(WorkspaceHub.Group(workspaceId)).SendAsync(WorkspaceHubContract.Pushed, new PushedDto(workspaceId, sha, userId), CancellationToken.None);
            // Warm the mirror in the background so the next mock/monitor read doesn't pay for the checkout, without making the
            // request wait for it (a cold mirror of 2,000 requests takes seconds). Readers compare against the bare tip, so they never see a stale one.
            _ = Task.Run(async () =>
            {
                try { await mirrors.RefreshAsync(workspaceId, CancellationToken.None); }
                catch (Exception ex) { log.LogError(ex, "Refreshing mirror of {WorkspaceId} failed", workspaceId); }
            }, CancellationToken.None);
        }
        return TypedResults.Empty;
    }

    static async Task PumpRequestAsync(HttpRequest request, Stream stdin, CancellationToken ct)
    {
        try
        {
            await using (stdin)
            {
                // git clients gzip large request bodies; http-backend wants them plain.
                if (request.Headers.ContentEncoding == "gzip")
                {
                    await using var gunzip = new GZipStream(request.Body, CompressionMode.Decompress, leaveOpen: true);
                    await gunzip.CopyToAsync(stdin, ct);
                }
                else await request.Body.CopyToAsync(stdin, ct);
            }
        }
        catch (IOException)
        {
            // git exited before reading everything (e.g. it rejected the request); its stdout carries the answer.
        }
    }

    static async Task<string> ReadLineAsync(Stream s, CancellationToken ct)
    {
        var line = new List<byte>(64);
        var b = new byte[1];
        while (await s.ReadAsync(b, ct) == 1 && b[0] != '\n') line.Add(b[0]);
        return Encoding.ASCII.GetString([.. line]).TrimEnd('\r');
    }
}
