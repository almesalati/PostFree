using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Scripting;

public sealed record TestResult(string Name, bool Passed, string? Error);

public sealed record RunResult(
    RequestItem Request,
    ResponseData? Response,
    IReadOnlyList<TestResult> Tests,
    IReadOnlyList<string> Console,
    string? Error)
{
    /// <summary>True if a script called setNextRequest; <see cref="NextRequest"/> null then means stop.</summary>
    public bool HasNextRequest { get; init; }
    public string? NextRequest { get; init; }
    /// <summary>Collection runner iteration (0-based).</summary>
    public int Iteration { get; init; }
}

/// <summary>Runs one Http/GraphQL request end-to-end: pre-request scripts (collection → folders → request), send, test scripts.</summary>
public sealed class RequestRunner(HttpEngine engine, ScriptEngine? scripts = null)
{
    readonly ScriptEngine _scripts = scripts ?? new ScriptEngine(engine);

    /// <summary>Scripts run against a clone of <paramref name="request"/>; the saved model is never mutated. Variable changes land in <paramref name="vars"/>.</summary>
    public async Task<RunResult> RunAsync(RequestItem request, VariableContext vars, CancellationToken ct = default)
    {
        if (request.Kind is not (RequestKind.Http or RequestKind.GraphQL))
            return new RunResult(request, null, [], [], "Use the WebSocket/gRPC session for this request.");

        var clone = JsonSerializer.Deserialize<RequestItem>(JsonSerializer.SerializeToUtf8Bytes(request, WorkspaceStore.Json), WorkspaceStore.Json)!;
        clone.Parent = request.Parent;
        clone.Path = request.Path;
        var ctx = new ScriptContext(vars, clone);
        var chain = request.Chain();

        // Scripts can block up to the timeout; keep them off the caller's (UI) thread.
        var error = await Task.Run(() => RunScripts(chain, s => s.PreRequest, "Pre-request", ctx, ct), ct).ConfigureAwait(false);
        if (error is null)
        {
            try
            {
                ctx.Response = await engine.SendAsync(clone, vars, ct).ConfigureAwait(false);
                error = await Task.Run(() => RunScripts(chain, s => s.Test, "Test", ctx, ct), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException)
            {
                error = ex.Message;
            }
        }
        return new RunResult(request, ctx.Response, ctx.Tests, ctx.Console, error)
        {
            HasNextRequest = ctx.HasNextRequest,
            NextRequest = ctx.NextRequest,
        };
    }

    string? RunScripts(IReadOnlyList<TreeItem> chain, Func<ScriptSet, string?> pick, string kind, ScriptContext ctx, CancellationToken ct)
    {
        foreach (var item in chain)
            if (_scripts.Run(pick(item.Scripts), ctx, ct) is { } err)
                return $"{kind} script of '{item.Name}': {err}";
        return null;
    }
}
