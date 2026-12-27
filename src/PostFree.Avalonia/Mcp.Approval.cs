using System.Text;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Mcp;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

/// <summary>Asking the user before a tool sends or deletes: in a notification of the app, and in their MCP client too when it can show a question. The first answer counts; the other question closes.</summary>
static partial class Mcp
{
    const string Refuse = "Don't allow";
    const int MaxShownRequests = 12;
    /// <summary>In the client the user sees the question where they work.</summary>
    static readonly TimeSpan ClientAskTimeout = TimeSpan.FromMinutes(10);
    /// <summary>In the app: below the 60 s after which many clients give up on a call, so nothing is sent for a client that stopped waiting.</summary>
    static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(45);

    /// <summary>One question at a time, however many clients call.</summary>
    static readonly SemaphoreSlim Asking = new(1, 1);

    /// <summary>What the user allowed until the app closes: hosts, and the code (scripts and the like) that may run with a send to them. UI thread.</summary>
    static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase), AllowedCode = [];

    /// <param name="Exact">All that decides what is sent: compared after the answer.</param>
    /// <param name="Hosts">Where it goes; empty when that isn't known before the send.</param>
    /// <param name="Code">What could send something elsewhere: scripts, OAuth 2 settings, switched off certificate checks. Empty when there is none.</param>
    internal sealed record SendLook(string Shown, string Exact, IReadOnlyList<string> Hosts, string Code);

    static async Task<T> OneAtATime<T>(Func<Task<T>> ask, CancellationToken ct)
    {
        await Asking.WaitAsync(ct);
        try { return await ask(); }
        finally { Asking.Release(); }
    }

    static Task AskAsync(McpCall call, string title, string message, string allow) => ChooseAsync(call, title, message, allow);

    /// <summary>Returns which of <paramref name="allow"/> (one or two) the user picked; throws when they refuse or don't answer.</summary>
    static async Task<string> ChooseAsync(McpCall call, string title, string message, params string[] allow)
    {
        // It ends up in a terminal: no escape sequences from a URL or a body.
        message = string.Concat(message.Where(c => c == '\n' || !char.IsControl(c)));
        using var open = CancellationTokenSource.CreateLinkedTokenSource(call.Token); // cancelled: both questions close
        var inClient = call.Ask?.Invoke($"PostFree: {title}\n\n{message}", [.. allow, Refuse], open.Token);
        if (inClient is not null) open.CancelAfter(ClientAskTimeout);
        Task<string?>? inApp = null;
        try
        {
            if (inClient is not { IsCompleted: true }) inApp = Start(() => AskInAppAsync(title, message, allow, inClient, open));
            if (inClient is not null && (inApp is null || await Task.WhenAny(inClient, inApp) == inClient))
            {
                var answer = await inClient;
                switch (answer.Kind)
                {
                    case McpAnswerKind.Chosen when allow.Contains(answer.Choice): return answer.Choice!;
                    case McpAnswerKind.NoAnswer: throw Unanswered();
                    case McpAnswerKind.Unsupported or McpAnswerKind.Closed: // only the app can ask, or still asks
                        open.CancelAfter(AskTimeout);
                        inApp ??= Start(() => AskInAppAsync(title, message, allow, null, open));
                        break;
                    default: throw Refused();
                }
            }
            string? picked;
            try { picked = await inApp!; }
            catch (OperationCanceledException) { picked = null; } // it waited behind another question
            return allow.Contains(picked) ? picked! : throw (picked is null && open.IsCancellationRequested ? Unanswered() : Refused());
        }
        finally
        {
            // Before the tool goes on: the app's notice is closed, and the client was told that its question is over.
            open.Cancel();
            if (inApp is not null) await Task.WhenAny(inApp);
            if (inClient is not null) await Task.WhenAny(inClient);
        }

        static McpToolException Refused() => new("The user refused this. Nothing was done. Ask them what they want instead of trying again.");
        static McpToolException Unanswered() => new("The user didn't answer in time. Nothing was done; ask them before you try again.");
    }

    /// <summary>The notice, one at a time. While the client asks too, closing the notice only puts it away: it is back when the user next comes to PostFree.</summary>
    static async Task<string?> AskInAppAsync(string title, string message, string[] allow, Task<McpAnswer>? inClient, CancellationTokenSource open)
    {
        while (true)
        {
            var picked = await OneAtATime(() =>
            {
                if (inClient is null) open.CancelAfter(AskTimeout); // counts from when it is shown
                return Ui.AskInNoticeAsync(title, message, allow, Refuse, open.Token);
            }, open.Token);
            if (picked is not null || inClient is null or { IsCompleted: true } || open.IsCancellationRequested) return picked;
            await Task.WhenAny(Ui.NextActivationAsync(open.Token), inClient);
            if (inClient.IsCompleted) return null; // closed in both places, or answered there
        }
    }

    /// <summary>Shows what would be sent and waits for the user, unless they allowed its host before. <paramref name="describe"/> runs again after
    /// the answer: what they allowed must still be what is sent.</summary>
    static async Task AskToSendAsync(McpCall call, string title, Func<SendLook> describe)
    {
        var (look, allowed) = await OnUi(() => (describe() is var l ? l : null!, IsAllowed(l))).ConfigureAwait(false);
        if (allowed) return;
        const string Once = "Allow once";
        var hosts = $"Allow {string.Join(", ", look.Hosts)} until PostFree closes";
        var picked = await ChooseAsync(call, title, look.Shown, look.Hosts.Count is > 0 and <= 3 ? [Once, hosts] : [Once]).ConfigureAwait(false);
        await OnUi(() =>
        {
            if (describe().Exact != look.Exact) throw new McpToolException("It changed while the user was asked. Nothing was sent.");
            if (picked == Once) return true;
            AllowedHosts.UnionWith(look.Hosts);
            AllowedCode.Add(look.Code);
            return true;
        }).ConfigureAwait(false);

        static bool IsAllowed(SendLook look) => look.Hosts.Count > 0 && look.Hosts.All(AllowedHosts.Contains) && (look.Code.Length == 0 || AllowedCode.Contains(look.Code));
    }

    /// <param name="scope">Whose variables resolve the URL: the saved request, or a stand-in for a one-off one.</param>
    static SendLook ShownRequest(WorkspaceViewModel ws, RequestItem request, TreeItem scope, EnvironmentModel? env)
    {
        var shown = new StringBuilder();
        var vars = ws.CreateVariableContext(scope, env);
        AppendRequest(shown, request, vars);
        shown.Append("\nEnvironment: ").Append(OneLine(ws.EnvironmentFor(scope, env)?.Display ?? "none"));
        if (request.Body.Mode != BodyMode.None) shown.Append("\nBody: ").Append(request.Body.Mode);
        if (request.Body.Raw is { Length: > 0 } raw) shown.Append("\n  ").Append((raw.Length > 400 ? raw[..400] + "…" : raw).ReplaceLineEndings("\n  "));
        if (request.Body.Form.Where(f => f.IsFile && f.Enabled).Select(f => f.Value).Append(request.Body.FilePath).Where(f => !string.IsNullOrEmpty(f)).ToList() is { Count: > 0 } files)
            shown.Append("\nFiles: ").Append(OneLine(string.Join(", ", files)));
        List<TreeItem> items = [.. scope.Chain(), request];
        var code = CodeOf(items, vars);
        if (code.Length > 0) shown.Append("\nIts scripts or sign-in run too.");
        return new(Hide(ws, shown.ToString(), SecretValues(ws)), Exact(vars, items), HostOf(request, vars) is { } host ? [host] : [], code);
    }

    static SendLook ShownRun(WorkspaceViewModel ws, Folder folder, EnvironmentModel? env, int iterations, IReadOnlyList<Dictionary<string, string>>? data = null)
    {
        var vars = ws.CreateVariableContext(folder, env);
        List<RequestItem> requests = [];
        List<Folder> folders = []; // their auth and scripts apply
        void Walk(Folder f)
        {
            folders.Add(f);
            requests.AddRange(f.Requests.Where(r => r.Kind is RequestKind.Http or RequestKind.GraphQL));
            foreach (var sub in f.Folders) Walk(sub);
        }
        Walk(folder);
        // A row of data can change where a request goes.
        // NOTE: with more rows than this the hosts count as unknown, so such a run always asks; resolve only the URLs' own variables to raise it.
        const int MaxRows = 100;
        List<string?> hosts = [];
        for (var row = 0; row < Math.Clamp(data?.Count ?? 1, 1, MaxRows); row++)
        {
            vars.Data.Clear();
            if (data?.Count > row) foreach (var (key, value) in data[row]) vars.Data[key] = value;
            hosts = [.. hosts.Union(requests.Select(r => HostOf(r, vars)), StringComparer.OrdinalIgnoreCase)];
        }
        if (data?.Count > MaxRows && !hosts.Contains(null)) hosts.Add(null);
        vars.Data.Clear();
        if (data?.Count > 0) foreach (var (key, value) in data[0]) vars.Data[key] = value;
        var shown = new StringBuilder();
        shown.Append(OneLine(folder.Name)).Append(": ").Append(requests.Count).Append(" requests").Append(iterations > 1 ? $", {iterations} times" : "")
            .Append("\nEnvironment: ").Append(OneLine(ws.EnvironmentFor(folder, env)?.Display ?? "none"))
            .Append("\nHosts: ").AppendJoin(", ", hosts.Select(h => h ?? "(set when it runs)")).Append('\n');
        foreach (var r in requests.Take(MaxShownRequests))
        {
            shown.Append('\n');
            AppendRequest(shown, r, vars);
        }
        if (requests.Count > MaxShownRequests) shown.Append("\n… and ").Append(requests.Count - MaxShownRequests).Append(" more");
        List<TreeItem> items = [.. folder.Chain(), .. folders.Skip(1), .. requests];
        return new(Hide(ws, shown.ToString(), SecretValues(ws)), Exact(vars, items), hosts.Contains(null) ? [] : [.. hosts.OfType<string>()],
            CodeOf(items, vars) is { Length: > 0 } code ? code + JsonSerializer.Serialize(data) : "");
    }

    /// <summary>The variables, and the items with their auth and scripts. Dynamic variables stay by name.</summary>
    static string Exact(VariableContext vars, IEnumerable<TreeItem> items) =>
        JsonSerializer.Serialize(new[] { vars.Environment, vars.Globals, vars.Collection }) + string.Concat(items.Select(ToJson));

    /// <summary>The code, and the addresses in the variables it can read: another address there needs another answer.</summary>
    static string CodeOf(IEnumerable<TreeItem> items, VariableContext vars)
    {
        var sb = new StringBuilder();
        foreach (var i in items)
        {
            foreach (var step in i.Scripts.Steps(ScriptStage.PreRequest).Concat(i.Scripts.Steps(ScriptStage.PostResponse)).Where(s => s.Enabled && s.Code.Length > 0)) sb.Append(step.Code).Append('\0');
            if (i.Auth.Type == AuthType.OAuth2) sb.Append(vars.Resolve(JsonSerializer.Serialize(i.Auth.Values))).Append('\0');
            if (i is RequestItem { Settings.ValidateCertificates: false }) sb.Append("no certificate check\0");
        }
        if (sb.Length == 0) return "";
        foreach (var (key, value) in vars.Environment.Concat(vars.Collection).Concat(vars.Globals).Where(v => IsAddress(v.Value))) sb.Append(key).Append('=').Append(value).Append('\0');
        return sb.ToString();

        static bool IsAddress(string value) => value.Contains("://", StringComparison.Ordinal)
            || value.Contains('.', StringComparison.Ordinal) && Uri.CheckHostName(value.Split('/', ':')[0]) != UriHostNameType.Unknown;
    }

    static void AppendRequest(StringBuilder sb, RequestItem request, VariableContext vars) => sb.Append(OneLine(request.Method)).Append(' ').Append(OneLine(ShownUrl(request, vars)));

    /// <summary>A dynamic variable has another value each time, so it is shown by name.</summary>
    static string ShownUrl(RequestItem request, VariableContext vars) =>
        request.UrlWithPathVariables() is var url && url.Contains("{{$", StringComparison.Ordinal) ? url : vars.Resolve(url);

    /// <summary>"api.example.com", or "http://localhost:8080" when it isn't encrypted; null when the URL doesn't say before the send.</summary>
    static string? HostOf(RequestItem request, VariableContext vars)
    {
        var url = vars.Resolve(request.UrlWithPathVariables());
        var end = url.IndexOf("://", StringComparison.Ordinal) is var s and >= 0 ? url.AsSpan(s + 3).IndexOfAny("/?#") is var e and >= 0 ? s + 3 + e : url.Length : -1;
        return end > 0 && !request.UrlWithPathVariables().Split('/', '?').Take(3).Any(p => p.Contains("{{$", StringComparison.Ordinal)) && !url[..end].Contains("{{", StringComparison.Ordinal)
            && Uri.TryCreate(url[..end], UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0 ? uri.Scheme == "https" ? uri.Authority : $"http://{uri.Authority}" : null;
    }

    /// <summary>So a name or URL can't add lines of its own to the question.</summary>
    static string OneLine(string text) => text.ReplaceLineEndings(" ");

    // ---- App dialogs during a tool ----

    /// <summary>Runs a step of the app whose dialogs nobody would answer: they are not shown, and what they say becomes the tool's error.</summary>
    static async Task<T> Quietly<T>(Func<Task<T>> work)
    {
        using var dialogs = Ui.KeepDialogs();
        try
        {
            var result = await work();
            return dialogs.Messages.Count == 0 ? result : throw new McpToolException(string.Join('\n', dialogs.Messages));
        }
        catch (McpToolException) when (dialogs.Messages.Count > 0) { throw new McpToolException(string.Join('\n', dialogs.Messages)); }
    }

    static Task<T> StartQuietly<T>(Func<Task<T>> f) => Start(() => Quietly(f));
}
