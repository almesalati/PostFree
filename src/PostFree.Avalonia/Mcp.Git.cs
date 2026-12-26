using System.Globalization;
using System.Text;
using System.Text.Json;
using PostFree.Core.Git;
using PostFree.Core.Mcp;
using PostFree.Core.Text;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

/// <summary>The workspace's git repository: state, history, commits, branches and sync, all through the app's own steps.</summary>
static partial class Mcp
{
    const int MaxDiffFiles = 50;

    static McpTool[] GitTools(MainViewModel main) =>
    [
        new("git_status", "The workspace's git state: branch, commits to push and pull, uncommitted files, branches, and whether PostFree commits changes by itself.",
            Schema(), (_, _) => GitStatusAsync(main)) { ReadOnly = true },
        new("git_history", "Lists commits, newest first: of the workspace, or of one request, folder or environment.",
            Schema(("id", "string", "Request, folder or environment id; default the whole workspace", false), ("limit", "integer", "At most this many; default 20", false)),
            (a, _) => GitHistoryAsync(main, a)) { ReadOnly = true },
        new("git_diff", "What changed, field by field: uncommitted changes by default, or one commit, or between two revisions.",
            Schema(("commit", "string", "Show what this commit changed", false), ("from", "string", "Older branch or commit", false), ("to", "string", "Newer branch or commit; default the files as they are now", false),
                ("id", "string", "Only this request, folder or environment", false)),
            (a, _) => GitDiffAsync(main, a)) { ReadOnly = true },
    ];

    static McpTool[] GitEditTools(MainViewModel main, bool askFirst) =>
    [
        new("git_commit", "Commits every change in the workspace, or only some files.",
            Schema(("message", "string", "The commit message", true), ("paths", "array", "Only these files, as git_status lists them", false)),
            (a, _) => StartQuietly(async () =>
            {
                var ws = Workspace(main);
                var (message, paths) = (Required(a, "message"), Strings(a, "paths"));
                return (paths.Count > 0 ? await ws.CommitFilesAsync(paths, message, amend: false) : await ws.CommitAsync(message)) ? "Committed" : "There was nothing to commit.";
            })),
        new("git_branch", "Creates and switches to a branch, switches, merges a branch into the current one, renames or deletes a local branch.",
            Schema(("action", "string", "create, switch, merge, rename or delete", true), ("name", "string", "The branch", true),
                ("from", "string", "create: where it starts; default the current branch", false), ("newName", "string", "rename: its new name", false)),
            (a, c) => GitBranchAsync(main, a, c, askFirst)) { Destructive = true },
        new("git_sync", "Pulls from and pushes to the server the workspace is shared on. A branch that isn't on the server yet is published.",
            Schema(), (_, c) => GitSyncAsync(main, c, askFirst)) { Destructive = true },
        new("git_restore", "Brings one request, folder or environment back to an earlier version. The change can be undone the same way.",
            Schema(("id", "string", "Request, folder or environment id", true), ("commit", "string", "Commit from git_history", true)),
            (a, _) => StartQuietly(async () =>
            {
                var ws = Workspace(main);
                await ws.RestoreAsync(FindFile(ws, a) ?? throw new McpToolException("id is required."), Required(a, "commit"));
                return "Restored";
            })) { Destructive = true },
        new("git_revert", "Adds a commit that undoes an earlier one.",
            Schema(("commit", "string", "Commit from git_history", true)),
            (a, _) => StartQuietly(async () => await Workspace(main).RevertAsync(Required(a, "commit")) ? "Reverted" : throw Conflicting())) { Destructive = true },
        new("git_discard", "Throws away uncommitted changes. They can't be brought back.",
            Schema(("paths", "array", "Files as git_status lists them", true)),
            (a, c) => GitDiscardAsync(main, a, c, askFirst)) { Destructive = true },
    ];

    static McpToolException Conflicting() => new("It did not finish. If there are conflicts, ask the user to resolve them in PostFree (Source control).");

    static async Task<string> GitStatusAsync(MainViewModel main)
    {
        var (state, branches, auto) = await Start(async () =>
        {
            var ws = Workspace(main);
            var (s, b) = await ws.RunGitAsync(g => (g.State(), g.Branches()));
            return (s, b, ws.AutoCommit);
        }).ConfigureAwait(false);
        var sb = new StringBuilder();
        sb.Append("Branch: ").Append(state.Branch).AppendLine(state.Upstream is null ? "  (not on a server)" : $"  ({state.Ahead} to push, {state.Behind} to pull)");
        if (state.Operation is { } operation) sb.Append("Unfinished: ").AppendLine(operation);
        sb.AppendLine(auto ? "PostFree commits each change by itself about 2 seconds later." : "Changes are committed only on request.");
        sb.Append("Uncommitted: ").Append(state.Uncommitted.Count).AppendLine(" files");
        AppendFiles(sb, state.Uncommitted);
        sb.AppendLine("Branches:");
        foreach (var b in branches) sb.Append("  ").Append(b.Name).AppendLine(b.IsCurrent ? "  (current)" : b.IsRemoteOnly ? "  (on the server only)" : "");
        return Cut(sb.ToString());
    }

    static void AppendFiles(StringBuilder sb, IEnumerable<FileChange> files)
    {
        foreach (var f in files) sb.Append("  ").Append(f.Kind).Append("  ").Append(f.Path).AppendLine(f.OldPath is { } old ? $"  (was {old})" : "");
    }

    static async Task<string> GitHistoryAsync(MainViewModel main, JsonElement a)
    {
        var limit = Math.Clamp(Int(a, "limit") ?? 20, 1, 500);
        var commits = await Start(() =>
        {
            var ws = Workspace(main);
            var path = ws.RelativePathOf(FindFile(ws, a));
            return ws.RunGitAsync(g => g.History(path, limit));
        }).ConfigureAwait(false);
        var sb = new StringBuilder();
        foreach (var c in commits) sb.AppendLine(CultureInfo.InvariantCulture, $"{c.Sha[..10]}  {c.When:yyyy-MM-dd HH:mm}  {c.Author}  {c.Message.Split('\n')[0]}");
        return sb.Length > 0 ? sb.ToString() : "No commits.";
    }

    static async Task<string> GitDiffAsync(MainViewModel main, JsonElement a)
    {
        var commit = Str(a, "commit") is { Length: > 0 } sha ? sha : null;
        var (from, to) = commit is not null ? (commit + "^", commit) : (Str(a, "from") is { Length: > 0 } f ? f : "HEAD", Str(a, "to") is { Length: > 0 } t ? t : null);
        var files = await Start(() =>
        {
            var ws = Workspace(main);
            var only = ws.RelativePathOf(FindFile(ws, a));
            var root = ws.Workspace.Root;
            return ws.RunGitAsync(g =>
            {
                var changes = g.Diff(from, to);
                if (only is not null) changes = [.. changes.Where(c => c.Path == only || c.OldPath == only)];
                return changes.Select((c, i) => (Change: c,
                    Old: i >= MaxDiffFiles || c.Kind == FileChangeKind.Added ? null : g.FileAt(from, c.OldPath ?? c.Path),
                    New: i >= MaxDiffFiles || c.Kind == FileChangeKind.Deleted ? null : to is null ? File.ReadAllText(Path.Combine(root, c.Path)) : g.FileAt(to, c.Path))).ToList();
            });
        }).ConfigureAwait(false);
        if (files.Count == 0) return "No changes.";
        var sb = new StringBuilder();
        for (var i = 0; i < files.Count && sb.Length <= MaxBodyChars; i++)
        {
            var (change, old, now) = files[i];
            AppendFiles(sb, [change]);
            if (i >= MaxDiffFiles) continue;
            if (RequestDiff.Diff(change.Path, old, now) is { } item)
                foreach (var c in item.Changes)
                    sb.Append("      ").Append(c.Path).Append(": ").AppendLine(c.Masked ? "changed (hidden)" : c.Kind switch
                    {
                        FieldChangeKind.Added => $"+ {c.New}",
                        FieldChangeKind.Removed => $"- {c.Old}",
                        _ => $"{c.Old} → {c.New}",
                    });
            else
                foreach (var line in TextDiff.Lines(old, now, 1).SelectMany(h => h.Lines))
                    sb.Append("      ").Append(line.Kind switch { DiffLineKind.Added => '+', DiffLineKind.Removed => '-', _ => ' ' }).Append(' ').AppendLine(line.Text);
        }
        return Cut(sb.ToString());
    }

    static async Task<string> GitBranchAsync(MainViewModel main, JsonElement a, McpCall call, bool askFirst)
    {
        var (action, name) = (Required(a, "action").ToLowerInvariant(), Required(a, "name"));
        if (action == "delete" && askFirst) await AskAsync(call, "Delete this branch?", OneLine(name) + "\n\nCommits that are only on it are lost.", "Delete").ConfigureAwait(false);
        return await StartQuietly(async () =>
        {
            var ws = Workspace(main);
            if (action == "switch" && ws.CurrentBranch == name) return $"Already on {name}";
            var done = action switch
            {
                "create" => await ws.CreateBranchAsync(name, Str(a, "from") is { Length: > 0 } from ? from : null),
                "switch" => await ws.SwitchBranchAsync(name),
                "merge" => await ws.MergeIntoCurrentAsync(name) ? true : throw Conflicting(),
                "rename" => await ws.RenameBranchAsync(name, Required(a, "newName")),
                "delete" => name != ws.CurrentBranch ? await ws.DeleteBranchAsync(name) : throw new McpToolException("The current branch can't be deleted. Switch to another first."),
                _ => throw new McpToolException("action must be create, switch, merge, rename or delete."),
            };
            return done ? $"Done. The current branch is {ws.CurrentBranch}." : throw new McpToolException("It could not be done.");
        }).ConfigureAwait(false);
    }

    static async Task<string> GitSyncAsync(MainViewModel main, McpCall call, bool askFirst)
    {
        var (branch, unpublished) = await Start(async () =>
        {
            var ws = Workspace(main);
            if (!ws.HasRemote) throw new McpToolException("This workspace isn't shared on a server.");
            return (ws.CurrentBranch, await ws.IsUnpublishedBranchAsync());
        }).ConfigureAwait(false);
        if (askFirst)
            await AskAsync(call, "Sync the workspace?", unpublished ? $"Publishes the branch {OneLine(branch)} to the server." : $"Pulls {OneLine(branch)} from the server and pushes your commits to it.", "Sync").ConfigureAwait(false);
        return await StartQuietly(async () =>
        {
            var ws = Workspace(main);
            if (ws.CurrentBranch != branch) throw new McpToolException("The branch changed while the user was asked. Nothing was synced.");
            if (unpublished) return await ws.PublishBranchAsync(branch) ? $"Published {branch}" : throw new McpToolException("It could not be published.");
            await ws.SyncCoreAsync(quiet: false);
            return ws.SyncStatus;
        }).ConfigureAwait(false);
    }

    static async Task<string> GitDiscardAsync(MainViewModel main, JsonElement a, McpCall call, bool askFirst)
    {
        var paths = Strings(a, "paths");
        if (paths.Count == 0) throw new McpToolException("paths is required.");
        if (askFirst) await AskAsync(call, "Discard uncommitted changes?", string.Join('\n', paths.Take(30).Select(OneLine)) + (paths.Count > 30 ? $"\n… and {paths.Count - 30} more" : ""), "Discard").ConfigureAwait(false);
        return await StartQuietly(async () =>
        {
            var ws = Workspace(main);
            var changes = (await ws.RunGitAsync(g => g.State())).Uncommitted.Where(c => paths.Contains(c.Path)).ToList();
            if (changes.Count != paths.Distinct().Count()) throw new McpToolException("Not all of these files have uncommitted changes. Look at git_status.");
            await ws.DiscardAsync(changes);
            return $"Discarded {changes.Count} files";
        }).ConfigureAwait(false);
    }

    /// <summary>The request, folder or environment with the call's <c>id</c>; null when none is given.</summary>
    static object? FindFile(WorkspaceViewModel ws, JsonElement a) => Str(a, "id") is not { Length: > 0 } text ? null
        : Guid.TryParse(text, out var id) && ((object?)ws.FindItem(id) ?? ws.Workspace.Environments.FirstOrDefault(e => e.Id == id)) is { } item ? item
        : throw new McpToolException("Nothing has that id. Use list_requests or list_environments.");

    static List<string> Strings(JsonElement a, string name) => Prop(a, name, JsonValueKind.Array) is { } list ? [.. list.EnumerateArray().Select(Text)] : [];
}
