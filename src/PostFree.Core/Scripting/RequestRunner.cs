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

/// <summary>Runs one Http/GraphQL request end-to-end: pre-request steps (collection → folders → request), send, post-response steps (same order).</summary>
public sealed class RequestRunner(HttpEngine engine, ScriptEngine? scripts = null)
{
    readonly ScriptEngine _scripts = scripts ?? new ScriptEngine(engine);

    /// <summary>Asks for the request's <c>{{$prompt}}</c> values before it runs. Null (unattended runs such as server monitors):
    /// a request with prompts fails with "needs user input".</summary>
    public PromptHandler? Prompt { get; set; }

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
        var error = await Task.Run(() => RunStage(chain, ScriptStage.PreRequest, ctx, ct), ct).ConfigureAwait(false);
        if (error is null)
        {
            try
            {
                ctx.Response = await engine.SendAsync(clone, vars, ct).ConfigureAwait(false);
                error = await Task.Run(() => RunStage(chain, ScriptStage.PostResponse, ctx, ct), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException
                or IOException or UnauthorizedAccessException) // a missing / locked body file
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

    /// <summary>Enabled steps of every item in the chain, in order. With several steps in an item's stage, its console lines are
    /// prefixed with the step label and errors name the step; a single plain script keeps the short form.</summary>
    string? RunStage(IReadOnlyList<TreeItem> chain, ScriptStage stage, ScriptContext ctx, CancellationToken ct)
    {
        var kind = stage == ScriptStage.PreRequest ? "Pre-request" : "Post-response";
        foreach (var item in chain)
        {
            var steps = item.Scripts.Steps(stage);
            for (var i = 0; i < steps.Count; i++)
            {
                if (!steps[i].Enabled) continue;
                var label = steps[i].Label(i);
                var logged = ctx.Console.Count;
                var err = _scripts.Run(steps[i].Code, ctx, ct);
                if (steps.Count > 1)
                    for (var n = logged; n < ctx.Console.Count; n++) ctx.Console[n] = $"[{label}] {ctx.Console[n]}";
                if (err is not null)
                    return steps.Count == 1 && string.IsNullOrEmpty(steps[i].Name)
                        ? $"{kind} script of '{item.Name}': {err}"
                        : $"{kind} step '{label}' of '{item.Name}': {err}";
            }
        }
        return null;
    }
}
