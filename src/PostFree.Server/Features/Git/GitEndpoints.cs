using System.Diagnostics;
using System.Globalization;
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
using PostFree.Server.Features.Branches;
using PostFree.Server.Features.Realtime;

namespace PostFree.Server.Features.Git;

/// <summary>
/// Git smart-HTTP: proxies <c>/git/{id}.git/...</c> to <c>git http-backend</c> run as a CGI process. Pushes are checked
/// against branch ownership (<see cref="BranchEndpoints.PushDenied"/>) before http-backend sees them: the ref command list
/// at the head of the request is read and either forwarded followed by the rest of the stream, or the whole push is
/// refused with a git report-status (<c>ng &lt;ref&gt; &lt;reason&gt;</c>) that git clients show per ref.
/// </summary>
public sealed class GitEndpoints : IEndpointGroup
{
    const int MaxCommandBytes = 8 << 20;

    public void Map(IEndpointRouteBuilder app) =>
        app.MapMethods("/git/{workspaceId:guid}.git/{**path}", [HttpMethods.Get, HttpMethods.Post], Proxy)
            .RequireAuthorization(p => p.AddAuthenticationSchemes(GitBasicHandler.SchemeName).RequireAuthenticatedUser())
            .ExcludeFromDescription();

    static async Task<Results<EmptyHttpResult, NotFound, ProblemHttpResult>> Proxy(
        Guid workspaceId, string? path, HttpContext ctx, ClaimsPrincipal user, AppDbContext db, IOptions<StorageOptions> storage,
        WorkspaceMirrors mirrors, RepoLocks locks, IHubContext<WorkspaceHub> hub, IConfiguration config, ILogger<GitEndpoints> log,
        CancellationToken ct)
    {
        try
        {
            var userId = user.Id();
            if (await db.RoleOfAsync(workspaceId, userId, ct) is not { } role) return TypedResults.NotFound();
            var push = path == "git-receive-pack" || ctx.Request.Query["service"] == "git-receive-pack";
            if (push && role < WorkspaceRole.Editor) return Problems.Forbidden("Viewers can't push.");
            var receivePack = path == "git-receive-pack" && HttpMethods.IsPost(ctx.Request.Method);

            // NOTE: pushes are unbounded (Kestrel's 30 MB default would break big pushes); add a configurable cap if abused.
            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;

            // git clients gzip large request bodies; http-backend wants them plain.
            await using var gunzip = ctx.Request.Headers.ContentEncoding == "gzip" ? new GZipStream(ctx.Request.Body, CompressionMode.Decompress, leaveOpen: true) : null;
            var body = (Stream?)gunzip ?? ctx.Request.Body;

            var commands = receivePack ? await ReadCommandsAsync(body, ct) : PushCommands.None;
            if (commands is null) return TypedResults.Problem(title: "Malformed push request.", statusCode: StatusCodes.Status400BadRequest);

            // Held until the push is recorded, so ownership checks, ref updates, merges and branch deletes never interleave.
            using var held = receivePack ? await locks.AcquireAsync(workspaceId, ct) : null;
            if (commands.Updates.Count > 0 && await BranchEndpoints.PushDenied(db, workspaceId, userId, role, commands.Updates, ct) is { } denied)
            {
                await body.CopyToAsync(Stream.Null, ct); // clients send the whole request (pack included) before reading the answer
                if (!commands.ReportStatus) return Problems.Forbidden($"Push rejected: {denied.Values.First()}.");
                await WriteRejectionAsync(ctx.Response, commands, denied, ct);
                return TypedResults.Empty;
            }

            var psi = new ProcessStartInfo(config["Git:Executable"] ?? "git", "http-backend")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            var env = psi.Environment;
            env["GIT_PROJECT_ROOT"] = storage.Value.ReposRoot;
            env["GIT_HTTP_EXPORT_ALL"] = "1";
            // History of shared refs is append-only (old repos too, hence env, not repo config). Deletes were checked above; whether a
            // move is a fast-forward is only known once the pack is in, so git checks it: owners may rewrite their own branches,
            // nobody may rewrite main or tags.
            // NOTE: the switch is per push, so a push moving main and an own branch together can't force the own branch either.
            if (commands.Updates.Any(u => u.Branch is null or Repos.DefaultBranch))
            {
                env["GIT_CONFIG_COUNT"] = "1";
                (env["GIT_CONFIG_KEY_0"], env["GIT_CONFIG_VALUE_0"]) = ("receive.denyNonFastForwards", "true");
            }
            env["PATH_INFO"] = $"/{workspaceId}.git/{path}";
            env["REQUEST_METHOD"] = ctx.Request.Method;
            env["QUERY_STRING"] = ctx.Request.QueryString.Value?.TrimStart('?') ?? "";
            env["CONTENT_TYPE"] = ctx.Request.ContentType ?? "";
            env["REMOTE_USER"] = userId;
            env["REMOTE_ADDR"] = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
            if (ctx.Request.Headers["Git-Protocol"].ToString() is { Length: > 0 } protocol) env["HTTP_GIT_PROTOCOL"] = protocol;

            using var git = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git http-backend.");
            await using var kill = ct.Register(() => { try { git.Kill(); } catch (InvalidOperationException) { } });
            var stderr = git.StandardError.ReadToEndAsync(ct);

            // NOTE: request and response are streamed end to end, so pack size doesn't cost memory. Only a push's ref commands
            // (read above) and its short report (held until the new branches are recorded) are buffered.
            var stdin = PumpRequestAsync(commands.Raw, body, git.StandardInput.BaseStream, ct);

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
            using var report = receivePack ? new MemoryStream() : null;
            await stdout.CopyToAsync(report ?? ctx.Response.Body, ct);

            await stdin;
            await git.WaitForExitAsync(ct);
            if (await stderr is { Length: > 0 } err) log.LogWarning("git http-backend {Path}: {Error}", path, err.Trim());

            if (receivePack && git.ExitCode == 0 && status == StatusCodes.Status200OK)
            {
                var tips = await BranchEndpoints.RecordPushAsync(db, hub, storage.Value.RepoPath(workspaceId), workspaceId, userId, commands.Updates, ct);
                // Tell open clients to pull now instead of at their next auto-sync, per branch that moved.
                foreach (var branch in commands.Updates.Select(u => u.Branch).OfType<string>().Distinct())
                    if (tips.TryGetValue(branch, out var sha))
                        await hub.Clients.Group(WorkspaceHub.Group(workspaceId)).SendAsync(WorkspaceHubContract.Pushed,
                            new PushedDto(workspaceId, sha, userId, branch), CancellationToken.None);
                // Warm the mirror in the background so the next mock/monitor read doesn't pay for the checkout, without making the
                // request wait for it (a cold mirror of 2,000 requests takes seconds). Readers compare against the bare tip, so they never see a stale one.
                _ = Task.Run(async () =>
                {
                    try { await mirrors.RefreshAsync(workspaceId, CancellationToken.None); }
                    catch (Exception ex) { log.LogError(ex, "Refreshing mirror of {WorkspaceId} failed", workspaceId); }
                }, CancellationToken.None);
            }
            if (report is not null)
            {
                report.Position = 0;
                await report.CopyToAsync(ctx.Response.Body, ct);
            }
            return TypedResults.Empty;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client hung up (git clients may close the connection as soon as they have what they need). `kill` stopped
            // git; there is nobody left to answer, and letting it escape only reports a normal disconnect as an error.
            return TypedResults.Empty;
        }
    }

    static async Task PumpRequestAsync(byte[] head, Stream body, Stream stdin, CancellationToken ct)
    {
        try
        {
            await using (stdin)
            {
                await stdin.WriteAsync(head, ct);
                await body.CopyToAsync(stdin, ct);
            }
        }
        catch (IOException)
        {
            // git exited before reading everything (e.g. it rejected the request); its stdout carries the answer.
        }
    }

    /// <summary>The ref commands at the head of a receive-pack request, the bytes they took and the client's capabilities.</summary>
    sealed record PushCommands(List<RefUpdate> Updates, byte[] Raw, bool ReportStatus, bool SideBand)
    {
        public static readonly PushCommands None = new([], [], false, false);
    }

    /// <summary>Reads pkt-lines (<c>shallow</c> lines, then <c>&lt;old&gt; &lt;new&gt; &lt;ref&gt;[\0caps]</c>) up to the flush
    /// packet; null when malformed.</summary>
    static async Task<PushCommands?> ReadCommandsAsync(Stream body, CancellationToken ct)
    {
        var raw = new MemoryStream();
        var updates = new List<RefUpdate>();
        string[] caps = [];
        var header = new byte[4];
        try
        {
            while (true)
            {
                var n = await body.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, ct);
                if (n == 0 && raw.Length == 0) return PushCommands.None; // empty body: nothing to check, http-backend answers
                if (n < 4 || !int.TryParse(header, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var length)) return null;
                raw.Write(header);
                if (length == 0) break;
                if (length < 4 || raw.Length + length > MaxCommandBytes) return null;
                var payload = new byte[length - 4];
                await body.ReadExactlyAsync(payload, ct);
                raw.Write(payload);

                var line = Encoding.UTF8.GetString(payload).TrimEnd('\n');
                if (line.StartsWith("shallow ", StringComparison.Ordinal)) continue;
                if (line.IndexOf('\0') is var nul and >= 0) (line, caps) = (line[..nul], line[(nul + 1)..].Split(' '));
                if (line.Split(' ') is not [var old, var @new, var name]) return null;
                updates.Add(new(old, @new, name));
            }
        }
        catch (EndOfStreamException)
        {
            return null;
        }
        return new(updates, raw.ToArray(), caps.Contains("report-status") || caps.Contains("report-status-v2"),
            caps.Contains("side-band-64k") || caps.Contains("side-band"));
    }

    /// <summary>Refuses every ref of the push (one bad ref fails it all, like an atomic push) with git's report-status.</summary>
    static async Task WriteRejectionAsync(HttpResponse response, PushCommands push, Dictionary<string, string> denied, CancellationToken ct)
    {
        var report = new MemoryStream();
        Pkt(report, "unpack ok\n"u8);
        foreach (var u in push.Updates)
            Pkt(report, Encoding.UTF8.GetBytes($"ng {u.Ref} {denied.GetValueOrDefault(u.Ref) ?? "rejected with the rest of the push"}\n"));
        report.Write("0000"u8);

        var answer = report;
        if (push.SideBand)
        {
            // Report-status travels on sideband channel 1; 995-byte chunks fit both side-band (1000) and side-band-64k.
            answer = new MemoryStream();
            foreach (var chunk in report.ToArray().Chunk(995)) Pkt(answer, [1, .. chunk]);
            answer.Write("0000"u8);
        }
        response.ContentType = "application/x-git-receive-pack-result";
        response.Headers.CacheControl = "no-cache";
        answer.Position = 0;
        await answer.CopyToAsync(response.Body, ct);
    }

    static void Pkt(MemoryStream to, ReadOnlySpan<byte> payload)
    {
        to.Write(Encoding.ASCII.GetBytes((payload.Length + 4).ToString("x4", CultureInfo.InvariantCulture)));
        to.Write(payload);
    }

    static async Task<string> ReadLineAsync(Stream s, CancellationToken ct)
    {
        var line = new List<byte>(64);
        var b = new byte[1];
        while (await s.ReadAsync(b, ct) == 1 && b[0] != '\n') line.Add(b[0]);
        return Encoding.ASCII.GetString([.. line]).TrimEnd('\r');
    }
}
