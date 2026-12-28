using System.Net.Http;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Plugins;
using PostFree.Core.Scripting;
using PostFree.Plugins;

namespace PostFree.Desktop.ViewModels;

public sealed partial class PluginService
{
    DeclaredHook[]? _hooks, _unattendedHooks;

    /// <summary>The hooks for one send from a request tab, or null when no active plugin declares one. Null costs one field read once the list is cached, and allocates nothing.
    /// Reads manifests only, so a plugin that has no hook is never activated by a send.</summary>
    /// <param name="requestName">The saved request's name, shown to the hooks.</param>
    public RequestHookSend? BeginSend(string requestName)
    {
        var hooks = _hooks ??= FindHooks();
        return hooks.Length == 0 ? null : new RequestHookSend(Runtime, hooks, requestName);
    }

    /// <summary>One request of a collection run or a monitor, through the hooks that declare <c>unattended</c>. One that fails is the request's error: nobody watches a run
    /// go out unsigned.</summary>
    public static async Task<RunResult> SendInRunAsync(RequestRunner runner, RequestItem request, VariableContext vars, CancellationToken ct)
    {
        if (Current is not { } service || (service._unattendedHooks ??= [.. (service._hooks ??= service.FindHooks()).Where(h => h.Unattended)]) is not { Length: > 0 } declared)
            return await runner.RunAsync(request, vars, ct).ConfigureAwait(false);
        var hooks = new RequestHookSend(service.Runtime, declared, request.Name);
        var result = hooks.WithNotes(await runner.RunAsync(request, vars, ct, hooks.BeforeSend).ConfigureAwait(false));
        // Waited for, unlike in a tab: a long run would pile them up.
        List<string> late = [];
        await hooks.AfterResponse(result.OriginalResponse ?? result.Response, late.Add).ConfigureAwait(false);
        return result with { Console = late.Count == 0 ? result.Console : [.. result.Console, .. late], Error = result.Error ?? hooks.Failure };
    }

    /// <summary>In plugin id order, then manifest order, so the order a request passes through them is stable.</summary>
    DeclaredHook[] FindHooks() =>
    [
        .. Active.OrderBy(e => e.Id, StringComparer.Ordinal)
            .SelectMany(e => e.Manifest!.Contributions.RequestHooks.Select(h => new DeclaredHook(e.Id, e.Manifest.Name, h.Id, h.Title, h.Unattended))),
    ];
}

/// <summary>A declared hook, from the manifest.</summary>
public sealed record DeclaredHook(string PluginId, string PluginName, string Id, string Title, bool Unattended = false)
{
    public string Label => $"Plugin \"{PluginName}\", hook \"{Title}\"";
}

/// <summary>One send passing through the active hooks. Everything a plugin returns stops at the outgoing <see cref="HttpRequestMessage"/>, which exists only for this send:
/// no Core type reaches a plugin and nothing a plugin returns reaches the saved request, the tab's editors or the workspace file.</summary>
public sealed class RequestHookSend
{
    /// <summary>A hook's time adds directly to the send, so this is short. Budgets add up across hooks.</summary>
    // NOTE: a hook that always hangs adds its budget to every send: it is never switched off, because silently skipping a signing hook is worse
    // than a slow send. If that proves a problem, the upgrade path is to offer the user a way to turn it off for the session, and say so in the console.
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    readonly PluginRuntime _runtime;
    readonly DeclaredHook[] _hooks;
    readonly string _requestName;
    readonly List<string> _notes = [];
    PluginRequest? _sent;
    Dictionary<string, PluginActivation>? _activations;

    internal RequestHookSend(PluginRuntime runtime, DeclaredHook[] hooks, string requestName)
    {
        (_runtime, _hooks, _requestName) = (runtime, hooks, requestName);
        BeforeSend = RunAsync;
    }

    /// <summary>The first hook that didn't do its work before this send, so the request went without it.</summary>
    public string? Failure { get; private set; }

    void Fail(string why)
    {
        Failure ??= why;
        _notes.Add("[error] " + why);
    }

    /// <summary>Goes to the send. Never fails or holds it past the budgets: the only thing it throws is the user's own cancellation.</summary>
    public BeforeSendHook BeforeSend { get; }

    /// <summary>The first send of a run waits here for its plugins to activate, because a signing hook skipped on one send would send the wrong request without saying so. That wait happens
    /// once per run, only with a hook plugin enabled, off the UI thread, is cancellable, and is bounded by one activation budget however many plugins there are, since they activate concurrently.</summary>
    async Task RunAsync(HttpRequestMessage message, string? sentBody, CancellationToken ct)
    {
        try
        {
            var plugins = _hooks.Select(h => h.PluginId).Distinct().Select(id => _runtime.ActivateAsync(id, ct));
            _activations = (await Task.WhenAll(plugins).ConfigureAwait(false)).ToDictionary(a => a.PluginId);
            var original = await ToPlugin(message, sentBody, ct).ConfigureAwait(false);
            var current = original;
            foreach (var hook in _hooks) current = await RunHookAsync(hook, current, ct).ConfigureAwait(false);
            Apply(message, original, current);
            _sent = current;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // Only a defect of ours can land here: everything a plugin does is contained by the runtime or by Checked. The original still goes out.
            Fail($"Plugin hooks were skipped for this send: {ex.Message}");
        }
    }

    async Task<PluginRequest> RunHookAsync(DeclaredHook hook, PluginRequest current, CancellationToken ct)
    {
        var activation = _activations![hook.PluginId];
        if (!activation.Succeeded || !activation.RequestHooks.TryGetValue(hook.Id, out var code))
        {
            Fail($"{hook.Label} did not run, so this request went without it: {activation.Fault ?? "the plugin did not register it."}");
            return current;
        }
        var input = current;
        var call = await _runtime.InvokeAsync<PluginRequest?>(hook.PluginId, "before-send", Budget, async token =>
        {
            try { return Checked(await code.BeforeSendAsync(input, token).ConfigureAwait(false), input); }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw Scrubbed(ex, input); }
        }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!call.Succeeded)
        {
            Fail($"{hook.Label}: {call.Error} The request went without its change.");
            return current;
        }
        if (call.Value is not { } changed) return current;
        if (Changes(current, changed) is { Length: > 0 } changes) _notes.Add($"[info] {hook.Label} changed the request: {changes}.");
        return changed;
    }

    /// <summary>Runs inside the budget, so a plugin's own list type that hangs or throws while it is read is contained like any other plugin code. Copies the headers so nothing changes after
    /// the check, and rejects what would make the send itself fail. An exception from a bad value counts as this hook failing. The next hook sees <see cref="PluginRequest.StreamedBody"/> as true again.</summary>
    static PluginRequest? Checked(PluginRequest? request, PluginRequest input)
    {
        if (request is null) return null;
        _ = new HttpMethod(request.Method);
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new InvalidDataException("it returned a URL that is not absolute http or https.");
        PluginHeader[] headers = [.. request.Headers];
        using var scratch = new HttpRequestMessage { Content = new ByteArrayContent([]) };
        foreach (var (name, value) in headers)
        {
            if (name is null || value is null) throw new InvalidDataException("it returned a header with no name or value.");
            if (!scratch.Headers.TryAddWithoutValidation(name, "x") && !scratch.Content.Headers.TryAddWithoutValidation(name, "x")) throw new InvalidDataException("it returned an invalid header name.");
            if (value.AsSpan().ContainsAny('\r', '\n', '\0')) throw new InvalidDataException($"it returned a line break in the value of header {name}.");
        }
        return request with { Headers = headers, StreamedBody = input.StreamedBody is null || !request.Body.IsEmpty ? null : request.StreamedBody };
    }

    async Task<PluginRequest> ToPlugin(HttpRequestMessage message, string? sentBody, CancellationToken ct)
    {
        List<PluginHeader> headers = [];
        foreach (var h in message.Headers.NonValidated)
            foreach (var value in h.Value) headers.Add(new(h.Key, value));
        if (message.Content is { } content)
            foreach (var h in content.Headers.NonValidated)
                foreach (var value in h.Value) headers.Add(new(h.Key, value));
        // NOTE: a file or multipart body streams from disk, so a hook gets its description (PluginRequest.StreamedBody), never its bytes, however small: it can't sign one, only replace it.
        // Upgrade path: a method on the contract for a hook to open the body as a stream, which adds a member without changing what hooks see by default.
        var inMemory = message.Content is ByteArrayContent;
        return new()
        {
            Name = _requestName,
            Method = message.Method.Method,
            Url = message.RequestUri?.OriginalString ?? "",
            Headers = headers,
            Body = inMemory ? await message.Content!.ReadAsByteArrayAsync(ct).ConfigureAwait(false) : default,
            StreamedBody = message.Content is null || inMemory ? null : sentBody ?? "a streamed body",
        };
    }

    /// <summary>Writes the final result onto the message, only if it differs. The checks in <see cref="Checked"/> mean none of this throws.</summary>
    static void Apply(HttpRequestMessage message, PluginRequest original, PluginRequest final)
    {
        if (ReferenceEquals(original, final)) return;
        if (final.Method != original.Method) message.Method = new(final.Method);
        if (final.Url != original.Url) message.RequestUri = new(final.Url);
        if (!KeepsBody(original, final)) message.Content = final.Body.IsEmpty ? null : new ByteArrayContent(final.Body.ToArray()); // the engine disposes the old one
        message.Headers.Clear();
        message.Content?.Headers.Clear();
        foreach (var (name, value) in final.Headers)
        {
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue; // computed from the body sent; a wrong one would fail the send
            if (!message.Headers.TryAddWithoutValidation(name, value)) message.Content?.Headers.TryAddWithoutValidation(name, value);
        }
    }

    static bool KeepsBody(PluginRequest original, PluginRequest final) =>
        original.StreamedBody is not null ? final.StreamedBody is not null && final.Body.IsEmpty : final.Body.Span.SequenceEqual(original.Body.Span);

    /// <summary>What a hook changed, for the console: which parts and which header names, never a value.</summary>
    static string Changes(PluginRequest before, PluginRequest after)
    {
        List<string> parts = [];
        if (before.Method != after.Method) parts.Add("the method");
        if (before.Url != after.Url) parts.Add("the URL");
        static ILookup<string, string> Values(PluginRequest r) => r.Headers.ToLookup(h => h.Name, h => h.Value, StringComparer.OrdinalIgnoreCase);
        var (old, updated) = (Values(before), Values(after));
        var names = old.Select(g => g.Key).Concat(updated.Select(g => g.Key)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => !old[n].SequenceEqual(updated[n])).ToList();
        if (names.Count > 0) parts.Add((names.Count == 1 ? "the header " : "the headers ") + string.Join(", ", names));
        if (!KeepsBody(before, after)) parts.Add($"the body (now {after.Body.Length:N0} bytes)");
        return string.Join(", ", parts);
    }

    /// <summary>A plugin's error text is its own and could quote what it was given, so this takes the place of its exception before the runtime logs it or the console shows it: the request's header
    /// values and query don't get that far. The plugin's type name and stack trace go with it; a plugin that wants those logs them itself.</summary>
    static InvalidOperationException Scrubbed(Exception ex, PluginRequest request)
    {
        var text = ex.Message;
        foreach (var h in request.Headers)
            if (h.Value is { Length: >= 4 }) text = text.Replace(h.Value, Prompts.Mask, StringComparison.Ordinal);
        var query = request.Url.IndexOf('?');
        if (query >= 0 && query < request.Url.Length - 1) text = text.Replace(request.Url[(query + 1)..], Prompts.Mask, StringComparison.Ordinal);
        return new(text);
    }

    /// <summary><paramref name="result"/> with what the hooks did, ahead of the request's own row in the console.</summary>
    public RunResult WithNotes(RunResult result)
    {
        if (_notes.Count == 0) return result;
        var at = Math.Clamp(result.PreRequestConsoleCount, 0, result.Console.Count);
        return result with
        {
            Console = [.. result.Console.Take(at), .. _notes, .. result.Console.Skip(at)],
            PreRequestConsoleCount = at + _notes.Count,
            Exchanges = [.. result.Exchanges.Select(x => x.ConsoleIndex >= at ? x with { ConsoleIndex = x.ConsoleIndex + _notes.Count } : x)],
        };
    }

    /// <summary>Tells the hooks that ran what came back, in the background: a response is on screen without waiting for them.</summary>
    /// <param name="response">The response as received, before any script changed it. Null when nothing came back.</param>
    /// <param name="report">Where a failure goes; called off the UI thread, after the send has finished.</param>
    /// <returns>Ends when every hook has heard it, or used up its budget. Never fails.</returns>
    public Task AfterResponse(ResponseData? response, Action<string> report)
    {
        if (response is null || _sent is not { } sent || _activations is not { } activations) return Task.CompletedTask;
        var seen = PluginService.ToPluginResponse(response);
        return Task.Run(async () =>
        {
            foreach (var hook in _hooks)
            {
                if (!activations[hook.PluginId].RequestHooks.TryGetValue(hook.Id, out var code)) continue;
                var call = await _runtime.InvokeAsync(hook.PluginId, "after-response", Budget, async token =>
                {
                    try { await code.AfterResponseAsync(sent, seen, token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { throw Scrubbed(ex, sent); }
                }).ConfigureAwait(false);
                if (!call.Succeeded) report($"[error] {hook.Label}: {call.Error}");
            }
        }, CancellationToken.None);
    }
}
