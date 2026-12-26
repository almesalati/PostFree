using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PostFree.Core.Http;
using PostFree.Core.Mcp;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

/// <summary>Driving the app (environment, tabs, workspaces), organizing many items at once, and the mock server, monitors and cookies.</summary>
static partial class Mcp
{
    static McpTool[] AppTools(MainViewModel main, bool askFirst) =>
    [
        new("select_environment", "Makes an environment the active one, as the picker in the toolbar does. The user's own sends use it too.",
            Schema(("environment", "string", "Environment name or id; empty for none", true)),
            (a, _) => OnUi(() =>
            {
                var ws = Workspace(main);
                var env = FindEnvironment(ws, a, null);
                ws.SetActiveEnvironment(env);
                return ws.ActiveEnvironment?.Id == env?.Id ? $"Active environment: {env?.Display ?? "none"}" : throw new McpToolException("It can't be active here: it is locked to another collection.");
            })),
        new("open_item", "Shows something to the user: a request, folder, collection or environment in a tab, or the workspace's home page.",
            Schema(("id", "string", "Id from list_requests or list_environments, or \"home\"", true)),
            (a, _) => OnUi(() =>
            {
                var ws = Workspace(main);
                if (Str(a, "id") == "home") ws.OpenHome();
                else if (FindFile(ws, a) is TreeItem item) ws.Open(item);
                else if (FindFile(ws, a) is EnvironmentModel env) ws.EditEnvironment(env);
                else throw new McpToolException("id is required.");
                return "Opened";
            })),
        new("close_tabs", "Closes tabs. Pinned tabs and tabs with unsaved edits stay open.",
            Schema(("ids", "array", "Ids of the open items; default every tab", false)),
            (a, _) => Start(async () =>
            {
                var ws = Workspace(main);
                var ids = Strings(a, "ids");
                var tabs = ws.Tabs.Where(t => ids.Count == 0 || t.Item is TreeItem i && ids.Contains(i.Id.ToString())).ToList();
                foreach (var tab in tabs.Where(t => !t.IsDirty && !t.IsPinned)) await ws.CloseTabAsync(tab);
                var kept = tabs.Where(ws.Tabs.Contains).Select(t => t.Title).ToList();
                return $"Closed {tabs.Count - kept.Count}" + (kept.Count > 0 ? ". Still open (pinned or unsaved): " + string.Join(", ", kept) : "");
            })),
        new("list_workspaces", "Lists the workspaces the user opened lately, with their folders. The open one is marked.", Schema(),
            (_, _) => OnUi(() => main.RecentWorkspaces.Count == 0 ? "None." : string.Join('\n', main.RecentWorkspaces.Select(r => $"{Path.GetFileName(r.TrimEnd('/', '\\'))}  {r}{(IsOpen(main, r) ? "  (open)" : "")}")))) { ReadOnly = true },
        new("check_variables", "Finds {{variables}} that requests use but nothing defines, and variables nothing uses.",
            Schema(Environment), (a, _) => CheckVariablesAsync(main, a)) { ReadOnly = true },
        new("mock_server", "The local mock server, which answers with the saved examples of one collection: its status, start or stop.",
            Schema(("action", "string", "status, start or stop", true), ("collectionId", "string", "start: the collection", false), ("port", "integer", "start: default 4010", false)),
            (a, _) => StartQuietly(() => MockServerAsync(main, a))),
        new("list_monitors", "Lists monitors (scheduled runs of a collection) with their last run.", Schema(),
            (_, _) => OnUi(() => ListMonitors(Workspace(main)))) { ReadOnly = true },
        new("run_monitor", "Runs a monitor now and returns the result.", Schema(("id", "string", "Id from list_monitors", true)),
            (a, c) => RunMonitorAsync(main, a, c, askFirst)),
        new("list_cookies", "Lists the cookies PostFree keeps, without their values.", Schema(),
            (_, _) => OnUi(() => CookieJar.List(Workspace(main).Engine.Cookies) is { Count: > 0 } cookies
                ? string.Join('\n', cookies.Select(k => $"{k.Domain}{k.Path}  {k.Name}{(k.Expires == default ? "" : $"  until {k.Expires:u}")}")) : "No cookies.")) { ReadOnly = true },
        .. GitTools(main),
    ];

    static McpTool[] AppEditTools(MainViewModel main, bool askFirst) =>
    [
        new("open_workspace", "Switches PostFree to another workspace from list_workspaces. Ids change with it; unsaved edits stay as drafts in the one it leaves.",
            Schema(("workspace", "string", "Its name or folder", true)), (a, _) => StartQuietly(() => OpenWorkspaceAsync(main, a))),
        new("save_tabs", "Saves the unsaved edits of open tabs. They are the user's own work: ask before you save them.",
            Schema(("ids", "array", "Ids of the open items; default every request, folder and environment tab", false)),
            (a, _) => StartQuietly(async () =>
            {
                var (ws, ids) = (Workspace(main), Strings(a, "ids"));
                return $"Saved {await ws.SaveAllAsync(ws.Tabs.Where(t => ids.Count == 0 ? t is RequestTabViewModel or FolderTabViewModel or EnvironmentsTabViewModel : t.Item is TreeItem i && ids.Contains(i.Id.ToString())))} tabs";
            })) { Destructive = true },
        new("replace_text", "Finds and replaces text in URLs, headers, bodies, scripts, auth and descriptions of many items at once. Use preview first. Names aren't changed.",
            Schema(("find", "string", "The text", true), ("replace", "string", "What to put there", true), ("id", "string", "Only in this folder or collection; default the whole workspace", false),
                ("regex", "boolean", "find is a .NET regular expression, and replace can use $1", false), ("ignoreCase", "boolean", "Default false", false), ("preview", "boolean", "Only list what would change", false)),
            (a, _) => ReplaceTextAsync(main, a)) { Destructive = true },
        new("sort_items", "Orders the folders and requests of a collection or folder.",
            Schema(("id", "string", "Folder or collection; default the list of collections", false), ("by", "string", "name (default), method or url", false), ("deep", "boolean", "Also in every folder below", false)),
            (a, _) => StartQuietly(async () =>
            {
                var ws = Workspace(main);
                var folder = Str(a, "id") is { Length: > 0 } ? FindItem(ws, a, "id") as Folder ?? throw new McpToolException("That is a request; name its folder.") : null;
                Func<TreeItem, string> key = (Str(a, "by") ?? "name").ToLowerInvariant() switch
                {
                    "name" => _ => "",
                    "method" => i => (i as RequestItem)?.Method ?? "",
                    "url" => i => (i as RequestItem)?.Url ?? "",
                    _ => throw new McpToolException("by must be name, method or url."),
                };
                var moved = await ws.SortAsync(folder, (x, y) => StringComparer.OrdinalIgnoreCase.Compare(key(x), key(y)) is not 0 and var c ? c
                    : string.Compare(x.Name, y.Name, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering), Prop(a, "deep", JsonValueKind.True) is not null);
                return moved == 0 ? "Already in that order." : $"Moved {moved} items";
            })),
        new("rename_variable", "Renames a variable everywhere: where it is defined, and in every request, script and value that uses it.",
            Schema(("from", "string", "Its name", true), ("to", "string", "The new name", true)),
            (a, _) => StartQuietly(async () => await Workspace(main).RenameVariableAsync(Required(a, "from"), VariableName(Required(a, "to"))) is { } files
                ? $"Changed {files} files" : throw new McpToolException("Tabs have unsaved edits, which this would overwrite, or the names are the same. Save or discard the edits first."))) { Destructive = true },
        new("save_example", "Saves an earlier response of a request as one of its examples, which the docs and the mock server use. It is shared through git: known secrets and cookies are left out, but look for personal data.",
            Schema(("id", "string", "Request id", true), ("index", "integer", "As in get_response; default the newest", false), ("name", "string", "Default its status", false)),
            (a, _) => SaveExampleAsync(main, a)),
        new("save_monitor", "Creates a monitor, or changes one. A monitor that is on runs by itself while PostFree is open.",
            Schema(("id", "string", "The monitor to change; leave out to create one", false), ("name", "string", "Its name", false), ("targetId", "string", "The collection or folder it runs", false),
                Environment, ("intervalMinutes", "integer", "Default 60", false), ("enabled", "boolean", "Default true", false)),
            (a, c) => SaveMonitorAsync(main, a, c, askFirst)) { Destructive = true },
        new("delete_monitor", "Deletes a monitor.", Schema(("id", "string", "Id from list_monitors", true)),
            async (a, c) =>
            {
                var name = await OnUi(() => FindMonitor(Workspace(main), a).Name).ConfigureAwait(false);
                if (askFirst) await AskAsync(c, "Delete this monitor?", OneLine(name), "Delete").ConfigureAwait(false);
                return await OnUi(() =>
                {
                    var ws = Workspace(main);
                    ws.DeleteMonitor(FindMonitor(ws, a));
                    return $"Deleted {name}";
                }).ConfigureAwait(false);
            }) { Destructive = true },
        new("clear_cookies", "Deletes cookies: all of them, or those of a domain or with a name.",
            Schema(("domain", "string", "Only this domain and its subdomains", false), ("name", "string", "Only cookies with this name", false)),
            (a, c) => ClearCookiesAsync(main, a, c, askFirst)) { Destructive = true },
        .. GitEditTools(main, askFirst),
    ];

    static bool IsOpen(MainViewModel main, string root) => string.Equals(main.Workspace?.Workspace.Root, root, StringComparison.OrdinalIgnoreCase);

    static async Task<string> OpenWorkspaceAsync(MainViewModel main, JsonElement a)
    {
        var wanted = Required(a, "workspace");
        // Only one the user opened before, not any folder on the computer.
        var roots = main.RecentWorkspaces.Where(r => string.Equals(r, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (roots.Count == 0) roots = [.. main.RecentWorkspaces.Where(r => string.Equals(Path.GetFileName(r.TrimEnd('/', '\\')), wanted, StringComparison.OrdinalIgnoreCase))];
        if (roots.Count != 1) throw new McpToolException(roots.Count == 0 ? "No such workspace. Use list_workspaces." : "Several have that name; give the folder.");
        if (!IsOpen(main, roots[0])) await main.OpenWorkspaceAsync(roots[0]);
        return IsOpen(main, roots[0]) ? $"Open: {main.Workspace!.Name}. Ids from before are no longer valid." : throw new McpToolException("It could not be opened.");
    }

    static async Task<string> CheckVariablesAsync(MainViewModel main, JsonElement a)
    {
        var (workspace, env, values) = await OnUi(() =>
        {
            var ws = Workspace(main);
            var e = FindEnvironment(ws, a, null) ?? ws.ActiveEnvironment;
            return (ws.Workspace, e, e is null ? null : ws.State.CurrentValues(e.Id));
        }).ConfigureAwait(false);
        var report = await Task.Run(() => VariableUsage.Analyze(workspace, env, values)).ConfigureAwait(false);
        var sb = new StringBuilder("With the environment ").Append(env?.Display ?? "none").AppendLine(":").Append("Not defined: ").Append(report.Missing.Count).AppendLine();
        foreach (var m in report.Missing)
            sb.Append("  ").Append(m.Name).Append("  used by ").AppendJoin(", ", m.UsedIn.Take(5).Select(i => $"{i.Name} ({i.Id})")).Append(m.UsedIn.Count > 5 ? $" and {m.UsedIn.Count - 5} more" : "").AppendLine(m.MaybeSetByScript ? "  (a script may set it)" : "");
        sb.Append("Not used: ").Append(report.Unused.Count).AppendLine();
        foreach (var u in report.Unused) sb.Append("  ").Append(u.Name).Append("  in ").AppendLine(u.Scope);
        return Cut(sb.ToString());
    }

    static async Task<string> ReplaceTextAsync(MainViewModel main, JsonElement a)
    {
        var (find, with) = (Required(a, "find"), Str(a, "replace") ?? throw new McpToolException("replace is required; it can be empty."));
        var ignoreCase = Prop(a, "ignoreCase", JsonValueKind.True) is not null;
        Func<string, string> replace;
        if (Prop(a, "regex", JsonValueKind.True) is null) replace = text => text.Replace(find, with, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        else
        {
            var regex = new Regex(find, RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : 0), TimeSpan.FromSeconds(1));
            replace = text => regex.Replace(text, with);
        }
        var preview = Prop(a, "preview", JsonValueKind.True) is not null;
        var changed = await StartQuietly(() =>
        {
            var ws = Workspace(main);
            var scope = Str(a, "id") is { Length: > 0 } ? FindItem(ws, a, "id") as Folder ?? throw new McpToolException("id must be a folder or collection; use update_item for one request.") : null;
            return ws.ReplaceTextAsync(scope, replace, preview, $"Replace {(find.Length > 40 ? find[..40] + "…" : find)}", (item, before, after) =>
            {
                if (LiteralSecret(before) is null && LiteralSecret(after) is { } where) throw new McpToolException($"{item.Name}: {where}");
            });
        }).ConfigureAwait(false);
        if (changed.Count == 0) return "Nothing matches.";
        var sb = new StringBuilder(preview ? "Would change " : "Changed ").Append(changed.Count).AppendLine(" items:");
        foreach (var c in changed) sb.Append(c.Item.Id).Append("  ").Append(c.Item.Name).Append(": ").AppendJoin(", ", c.Fields.Take(10)).AppendLine(c.Fields.Count > 10 ? " …" : "");
        return Cut(sb.ToString());
    }

    static async Task<string> SaveExampleAsync(MainViewModel main, JsonElement a)
    {
        var (root, id) = await OnUi(() => (Workspace(main).Workspace.Root, FindRequest(Workspace(main), a).Id)).ConfigureAwait(false);
        var index = Int(a, "index") ?? 0;
        var response = await Task.Run(() =>
        {
            var history = new ResponseHistory(root);
            var entries = history.List(id);
            if (index < 0 || index >= entries.Count) throw new McpToolException(entries.Count == 0 ? "No responses are kept for this request. Send it first." : $"index must be from 0 to {entries.Count - 1}.");
            var entry = history.Load(id, entries[index]) ?? throw new McpToolException("That response is no longer there.");
            return entry.BodyTruncated ? throw new McpToolException("That response is too large: only the first part of it was kept.") : entry.ToResponse();
        }).ConfigureAwait(false);
        if (IsBinary(response.ContentType, response.Body)) throw new McpToolException("Only text responses can be examples.");
        return await StartQuietly(async () =>
        {
            var ws = Workspace(main);
            var request = FindRequest(ws, a);
            var secrets = SecretValues(ws);
            var example = new ResponseExample
            {
                Name = Str(a, "name") is { Length: > 0 } name ? name : $"{response.StatusCode} {response.ReasonPhrase}".Trim(),
                Status = response.StatusCode,
                Headers = [.. response.Headers.Where(h => !h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)).Select(h => new KeyValue { Key = h.Key, Value = Hide(ws, h.Value, secrets) })],
                Body = Hide(ws, response.BodyText, secrets),
            };
            await ws.PatchAsync(request, new JsonObject { ["examples"] = JsonSerializer.SerializeToNode<List<ResponseExample>>([.. request.Examples, example], WorkspaceStore.Json) });
            return $"Saved the example {example.Name}. {request.Name} has {request.Examples.Count}.";
        }).ConfigureAwait(false);
    }

    // ---- Mock server, monitors, cookies ----

    static async Task<string> MockServerAsync(MainViewModel main, JsonElement a)
    {
        var ws = Workspace(main);
        var mocks = ws.GetMocks();
        main.HookMocks(mocks); // the status bar shows it
        switch (Required(a, "action").ToLowerInvariant())
        {
            case "status": break;
            case "stop":
                mocks.Stop();
                break;
            case "start":
                if (FindItem(ws, a, "collectionId") is not Folder { Parent: null } collection) throw new McpToolException("collectionId must be a collection's id.");
                var port = Int(a, "port") ?? mocks.Port;
                if (port is < 1024 or > 65535) throw new McpToolException("port must be from 1024 to 65535.");
                mocks.Stop();
                (mocks.Collection, mocks.Port) = (collection, port);
                await mocks.StartCommand.ExecuteAsync(null);
                break;
            default: throw new McpToolException("action must be status, start or stop.");
        }
        return mocks.IsRunning ? $"{mocks.Status} on {mocks.Url}" : mocks.Status;
    }

    static MonitorModel FindMonitor(WorkspaceViewModel ws, JsonElement a) =>
        Guid.TryParse(Str(a, "id"), out var id) && ws.Workspace.Monitors.FirstOrDefault(m => m.Id == id) is { } monitor ? monitor : throw new McpToolException("No monitor with that id. Use list_monitors.");

    static string ListMonitors(WorkspaceViewModel ws)
    {
        var sb = new StringBuilder();
        foreach (var m in ws.Workspace.Monitors)
        {
            sb.Append(m.Id).Append("  ").Append(m.Name).Append("  runs ").Append((ws.FindItem(m.FolderId ?? m.CollectionId) as Folder)?.Name ?? "(missing)").Append(" every ").Append(m.IntervalMinutes).Append(" min").Append(m.Enabled ? "" : "  (off)");
            if (ws.Workspace.Environments.FirstOrDefault(e => e.Id == m.EnvironmentId) is { } env) sb.Append("  with ").Append(env.Display);
            if (MonitorScheduler.For(ws)?.LastRun(m.Id) is { } run) sb.Append(CultureInfo.InvariantCulture, $"  last {run.StartedAt:u}: {run.PassedTests}/{run.TotalTests} tests passed, {run.Errors} errors");
            sb.AppendLine();
        }
        return sb.Length > 0 ? sb.ToString() : "No monitors.";
    }

    static async Task<string> RunMonitorAsync(MainViewModel main, JsonElement a, McpCall call, bool askFirst)
    {
        if (askFirst)
            await AskToSendAsync(call, "Run this monitor?", () =>
            {
                var ws = Workspace(main);
                var m = FindMonitor(ws, a);
                return ShownRun(ws, ws.FindItem(m.FolderId ?? m.CollectionId) as Folder ?? throw new McpToolException("What it runs is gone."), ws.Workspace.Environments.FirstOrDefault(e => e.Id == m.EnvironmentId), 1);
            }).ConfigureAwait(false);
        var run = await Start(() =>
        {
            var ws = Workspace(main);
            return (MonitorScheduler.For(ws) ?? throw new McpToolException("Monitors aren't ready yet.")).RunNowAsync(FindMonitor(ws, a));
        }).ConfigureAwait(false) ?? throw new McpToolException("It is already running.");
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{run.PassedTests}/{run.TotalTests} tests passed, {run.Errors} errors, {(int)run.Duration.TotalMilliseconds} ms");
        foreach (var r in run.Results)
        {
            sb.Append("  ").Append(r.Name).Append("  ").AppendLine(r.Error ?? $"{r.Status}  {r.Ms} ms");
            foreach (var t in r.FailedTests) sb.Append("    FAIL ").AppendLine(t);
        }
        return Cut(sb.ToString());
    }

    static async Task<string> SaveMonitorAsync(MainViewModel main, JsonElement a, McpCall call, bool askFirst)
    {
        (MonitorModel? Existing, string Name, Folder Target, EnvironmentModel? Env, int Minutes, bool Enabled) Read()
        {
            var ws = Workspace(main);
            var m = Str(a, "id") is { Length: > 0 } ? FindMonitor(ws, a) : null;
            var target = Str(a, "targetId") is { Length: > 0 } || m is null ? FindItem(ws, a, "targetId") as Folder ?? throw new McpToolException("targetId must be a collection or folder.")
                : ws.FindItem(m.FolderId ?? m.CollectionId) as Folder ?? throw new McpToolException("What it runs is gone; give a targetId.");
            var minutes = Int(a, "intervalMinutes") ?? m?.IntervalMinutes ?? 60;
            if (minutes < 1) throw new McpToolException("intervalMinutes must be at least 1.");
            return (m, Str(a, "name")?.Trim() is { Length: > 0 } name ? name : m?.Name ?? $"{target.Name} monitor", target,
                FindEnvironment(ws, a, target.Collection) ?? ws.Workspace.Environments.FirstOrDefault(e => e.Id == m?.EnvironmentId), minutes,
                Prop(a, "enabled", JsonValueKind.False) is null && (Prop(a, "enabled", JsonValueKind.True) is not null || (m?.Enabled ?? true)));
        }

        // A monitor that is on sends by itself from then on.
        if (askFirst && await OnUi(() => Read().Enabled).ConfigureAwait(false))
            await AskMonitorAsync().ConfigureAwait(false);
        return await OnUi(() =>
        {
            var (existing, name, target, env, minutes, enabled) = Read();
            var m = Workspace(main).SaveMonitor(existing, name, target, env, minutes, enabled);
            return $"Saved {m.Id}  {m.Name}";
        }).ConfigureAwait(false);

        async Task AskMonitorAsync()
        {
            SendLook Look()
            {
                var (_, name, target, env, minutes, _) = Read();
                var run = ShownRun(Workspace(main), target, env, 1);
                return run with { Shown = $"{OneLine(name)}, every {minutes} minutes while PostFree is open:\n\n{run.Shown}" };
            }
            var before = await OnUi(Look).ConfigureAwait(false);
            await AskAsync(call, "Turn on this monitor?", before.Shown, "Turn on").ConfigureAwait(false);
            if (await OnUi(Look).ConfigureAwait(false) is var now && (now.Exact != before.Exact || now.Shown != before.Shown)) throw new McpToolException("It changed while the user was asked. Nothing was saved.");
        }
    }

    static async Task<string> ClearCookiesAsync(MainViewModel main, JsonElement a, McpCall call, bool askFirst)
    {
        var (domain, name) = (Str(a, "domain")?.TrimStart('.'), Str(a, "name"));
        List<Cookie> Matching() => [.. CookieJar.List(Workspace(main).Engine.Cookies).Where(k => (string.IsNullOrEmpty(name) || k.Name == name)
            && (string.IsNullOrEmpty(domain) || k.Domain.TrimStart('.') is var d && (d.Equals(domain, StringComparison.OrdinalIgnoreCase) || d.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))))];
        var found = await OnUi(Matching).ConfigureAwait(false);
        if (found.Count == 0) return "No cookies match.";
        if (askFirst) await AskAsync(call, "Delete these cookies?", string.Join('\n', found.Take(20).Select(k => OneLine($"{k.Domain}  {k.Name}"))) + (found.Count > 20 ? $"\n… and {found.Count - 20} more" : ""), "Delete").ConfigureAwait(false);
        return await OnUi(() =>
        {
            var (ws, cookies) = (Workspace(main), Matching());
            foreach (var cookie in cookies) CookieJar.Delete(ws.Engine.Cookies, cookie);
            ws.SaveCookies();
            return $"Deleted {cookies.Count} cookies";
        }).ConfigureAwait(false);
    }
}
