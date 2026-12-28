using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Scripting;

public sealed record TestResult(string Name, bool Passed, string? Error);

/// <summary>A script error's place: the item (request, folder or collection) whose step failed, the stage, the step's index in that
/// stage, and the 1-based line and column in the step's code.</summary>
public sealed record ScriptErrorLocation(Guid ItemId, ScriptStage Stage, int Step, int Line, int Column);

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
    /// <summary>A pre-request script called <c>pf.execution.skipRequest()</c>: nothing was sent and <see cref="Error"/> says so.</summary>
    public bool Skipped { get; init; }
    /// <summary>The script step that failed and where, when <see cref="Error"/> is a script error with a known position.</summary>
    public ScriptErrorLocation? ScriptError { get; init; }
    /// <summary>Collection runner iteration (0-based).</summary>
    public int Iteration { get; init; }
    /// <summary>The response as received; set only when a post-response script changed it (<see cref="Response"/> is then the changed one).</summary>
    public ResponseData? OriginalResponse { get; init; }
    /// <summary>HTML from <c>pf.visualizer.set</c>; null if never called or cleared.</summary>
    public string? Visualizer { get; init; }
    /// <summary><c>pf.sendRequest</c> calls of every stage, in order (<see cref="ScriptExchange.ConsoleIndex"/> places them among <see cref="Console"/>).</summary>
    public IReadOnlyList<ScriptExchange> Exchanges { get; init; } = [];
    /// <summary>Console line count after the pre-request stage: where the main request goes in the log.</summary>
    public int PreRequestConsoleCount { get; init; }
}

/// <summary>Runs one Http/GraphQL request end-to-end: pre-request steps (collection → folders → request), send, post-response steps (same order).</summary>
public sealed class RequestRunner(HttpEngine engine, ScriptEngine? scripts = null)
{
    readonly ScriptEngine _scripts = scripts ?? new ScriptEngine(engine);

    /// <summary>The error of a run the user cancelled (the send, or a <c>{{$prompt}}</c> dialog).</summary>
    public const string CancelledMessage = "Request cancelled.";
    public const string SkippedMessage = "Not sent: a pre-request script called pf.execution.skipRequest().";

    /// <summary>Asks for the request's <c>{{$prompt}}</c> values before it runs. Null (unattended runs such as server monitors):
    /// a request with prompts fails with "needs user input".</summary>
    public PromptHandler? Prompt { get; set; }

    /// <summary>Scripts run against a clone of <paramref name="request"/>; the saved model is never mutated. Variable changes land in <paramref name="vars"/>.
    /// <c>{{$prompt}}</c> values are asked first (<see cref="Prompt"/>) and answered for this send only, so a collection run asks each time.</summary>
    /// <param name="beforeSend">Applies to the main request only, not a script's <c>pf.sendRequest</c>. A request tab passes one; collection runs and monitors only for the plugin hooks that declare <c>unattended</c>.</param>
    public Task<RunResult> RunAsync(RequestItem request, VariableContext vars, CancellationToken ct = default, BeforeSendHook? beforeSend = null)
    {
        if (request.Kind is not (RequestKind.Http or RequestKind.GraphQL))
            return Task.FromResult(new RunResult(request, null, [], [], "Use the WebSocket/gRPC session for this request."));
        var fields = Prompts.Find(request, vars); // allocation-free when nothing mentions $prompt
        return fields.Count == 0 && vars.Prompts.Count == 0 ? RunCoreAsync(request, vars, [], beforeSend, ct) : RunPromptedAsync(request, vars, fields, beforeSend, ct);
    }

    async Task<RunResult> RunPromptedAsync(RequestItem request, VariableContext vars, IReadOnlyList<PromptField> fields, BeforeSendHook? beforeSend, CancellationToken ct)
    {
        if (fields.Count > 0)
        {
            if (Prompt is null)
                return new RunResult(request, null, [], [], "This request needs user input ({{$prompt}}): " + string.Join(", ", fields.Select(f => f.Label)));
            if (await Prompt(request.Name, fields, ct).ConfigureAwait(false) is not { } answers)
                return new RunResult(request, null, [], [], CancelledMessage);
            foreach (var f in fields) vars.Prompts[f.Label] = answers.GetValueOrDefault(f.Label) ?? f.Default ?? "";
        }
        // Answers given by the caller count too; prompts reached through variables are in fields.
        string[] secrets = [.. Prompts.Find(request).Concat(fields).Where(f => f.Secret)
            .Select(f => vars.Prompts.GetValueOrDefault(f.Label) ?? "").Where(s => s.Length > 0).Distinct()];
        try { return await RunCoreAsync(request, vars, secrets, beforeSend, ct).ConfigureAwait(false); }
        finally
        {
            foreach (var f in fields) vars.Prompts.Remove(f.Label);
        }
    }

    async Task<RunResult> RunCoreAsync(RequestItem request, VariableContext vars, string[] secrets, BeforeSendHook? beforeSend, CancellationToken ct)
    {
        var clone = JsonSerializer.Deserialize<RequestItem>(JsonSerializer.SerializeToUtf8Bytes(request, WorkspaceStore.Json), WorkspaceStore.Json)!;
        clone.Parent = request.Parent;
        clone.Path = request.Path;
        var ctx = new ScriptContext(vars, clone);
        var chain = request.Chain();
        vars.TakeNamed(); // {{$guid as orderId}}: one value per send

        // Scripts can block up to the timeout; keep them off the caller's (UI) thread.
        var error = await Task.Run(() => RunStage(chain, ScriptStage.PreRequest, ctx, ct), ct).ConfigureAwait(false);
        var preConsole = ctx.Console.Count;
        if (error is null && ctx.SkipRequest) error = SkippedMessage;
        else if (error is null)
        {
            try
            {
                ctx.Response = await engine.SendAsync(clone, vars, beforeSend, ct).ConfigureAwait(false);
                error = await Task.Run(() => RunStage(chain, ScriptStage.PostResponse, ctx, ct), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                error = CancelledMessage; // the user's cancel, not a failure (a timeout arrives as HttpRequestException)
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException
                or IOException or UnauthorizedAccessException) // a missing / locked body file
            {
                error = ex.Message;
            }
        }
        // Secret prompt answers never reach the recorded request, the console, the visualizer or the error in clear.
        if (secrets.Length > 0)
        {
            // A form body escapes spaces as '+'.
            secrets = [.. secrets.Concat(secrets.Select(s => Uri.EscapeDataString(s).Replace("%20", "+", StringComparison.Ordinal))).Distinct()];
            ctx.Response = Mask(ctx.Response, secrets);
            ctx.OriginalResponse = Mask(ctx.OriginalResponse, secrets);
            for (var i = 0; i < ctx.Console.Count; i++) ctx.Console[i] = Prompts.MaskSecrets(ctx.Console[i], secrets)!;
            ctx.Visualizer = Prompts.MaskSecrets(ctx.Visualizer, secrets);
            error = Prompts.MaskSecrets(error, secrets);
            for (var i = 0; i < ctx.Exchanges.Count; i++)
            {
                var x = ctx.Exchanges[i];
                ctx.Exchanges[i] = x with { Url = Prompts.MaskSecrets(x.Url, secrets)!, Response = Mask(x.Response, secrets), Error = Prompts.MaskSecrets(x.Error, secrets) };
            }
        }
        return new RunResult(request, ctx.Response, ctx.Tests, ctx.Console, error)
        {
            HasNextRequest = ctx.HasNextRequest,
            NextRequest = ctx.NextRequest,
            OriginalResponse = ctx.OriginalResponse,
            Visualizer = ctx.Visualizer,
            Exchanges = ctx.Exchanges,
            PreRequestConsoleCount = preConsole,
            Skipped = ctx.SkipRequest,
            ScriptError = ctx.ErrorAt,
        };
    }

    static ResponseData? Mask(ResponseData? r, string[] secrets) => r is null ? null : r with
    {
        RequestUrl = Prompts.MaskSecrets(r.RequestUrl, secrets),
        SentMethod = Prompts.MaskSecrets(r.SentMethod, secrets),
        SentBody = Prompts.MaskSecrets(r.SentBody, secrets),
        SentHeaders = r.SentHeaders is null ? null : [.. r.SentHeaders.Select(h => KeyValuePair.Create(h.Key, MaskHeader(h.Value, secrets)))],
    };

    /// <summary>Also masks a Basic credential whose decoded user:password holds a secret.</summary>
    static string MaskHeader(string value, string[] secrets)
    {
        if (value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value[6..].Trim()));
                if (Prompts.MaskSecrets(decoded, secrets) != decoded) return "Basic " + Prompts.Mask;
            }
            catch (FormatException) { } // not Base64: masked as text below
        }
        return Prompts.MaskSecrets(value, secrets)!;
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
                if (err is not null && ctx.ErrorLine > 0) ctx.ErrorAt = new ScriptErrorLocation(item.Id, stage, i, ctx.ErrorLine, ctx.ErrorColumn);
                if (steps.Count > 1)
                    for (var n = logged; n < ctx.Console.Count; n++) ctx.Console[n] = $"[{label}] {ctx.Console[n]}";
                if (err is not null)
                    return steps.Count == 1 && string.IsNullOrEmpty(steps[i].Name)
                        ? $"{kind} script of '{item.Name}': {err}"
                        : $"{kind} step '{label}' of '{item.Name}': {err}";
                if (stage == ScriptStage.PreRequest && ctx.SkipRequest) return null; // the rest of the pre-request steps don't run either
            }
        }
        return null;
    }
}
