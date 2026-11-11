using System.Diagnostics;
using System.Text.Json.Serialization;
using PostFree.Core.Http;

namespace PostFree.Core.Ssh;

// Saved commands, as workspace files under hosts/snippets/[<folder>/]<name>.snippet.json (WorkspaceStore.Hosts.cs): plain folders
// (no group.json) that nest. Property order is the on-disk key order and is pinned by a test: append new properties, never reorder.

/// <summary>A saved shell command: run in a terminal or broadcast to many hosts. <see cref="Command"/> may hold <c>{{variables}}</c>.</summary>
public sealed class HostSnippet
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public string? Description { get; set; }
    public List<string> Labels { get; set; } = [];

    [JsonIgnore] public string Path { get; set; } = "";
    /// <summary>Its folder under hosts/snippets/ ("db/backups"), "" at the top; from the file's place, not stored in it.</summary>
    [JsonIgnore] public string Folder { get; set; } = "";
    /// <summary>"db / backups / Vacuum" where a list shows snippets of every folder at once.</summary>
    [JsonIgnore] public string Display => Folder.Length == 0 ? Name : Folder.Replace("/", " / ", StringComparison.Ordinal) + " / " + Name;

    /// <summary>
    /// A folder path as typed ("db\backups ", "/ops/"): '/'-separated, trimmed segments; null when a segment can't be a folder name
    /// (".", "..", a leading dot or a character the file system refuses).
    /// </summary>
    public static string? CleanFolder(string? folder) => Storage.WorkspaceStore.CleanFolder(folder);
}

/// <summary>Resolving a snippet's variables as requests do: the environment first, then a prompt for what's still missing.</summary>
public static class SnippetVariables
{
    /// <summary>
    /// What the user is asked before running <paramref name="command"/>: its <c>{{$prompt}}</c>s, then each plain <c>{{name}}</c> that
    /// <paramref name="vars"/> doesn't define (asked as a text field labelled with the name).
    /// </summary>
    public static IReadOnlyList<PromptField> Questions(string command, VariableContext vars)
    {
        List<PromptField> fields = [.. Prompts.Find(command).Where(f => !vars.Prompts.ContainsKey(f.Label))];
        foreach (var m in VariableContext.VarPattern().EnumerateMatches(command))
        {
            var name = command.AsSpan(m.Index + 2, m.Length - 4).Trim().ToString();
            if (name[0] != '$' && vars.Get(name) is null && fields.TrueForAll(f => f.Label != name)) fields.Add(new PromptField(name, null, false, false));
        }
        return fields;
    }

    /// <summary>Puts the answers where <see cref="VariableContext.Resolve"/> finds them: prompts by label, missing variables as locals.</summary>
    public static void Apply(VariableContext vars, IReadOnlyDictionary<string, string> answers)
    {
        foreach (var (label, value) in answers)
        {
            vars.Prompts[label] = value;
            if (vars.Get(label) is null) vars.Local[label] = value;
        }
    }
}

public enum BroadcastState { Queued, Running, Succeeded, Failed, Error, Cancelled }

/// <summary>One host's result: <see cref="BroadcastState.Failed"/> is a non-zero exit, <see cref="BroadcastState.Error"/> no run at all (connect, auth).</summary>
public sealed record BroadcastOutcome(BroadcastState State, int? ExitCode, string Output, string Error, TimeSpan Duration);

/// <summary>Runs one command on many hosts in parallel, at most a given number at a time.</summary>
public static class Broadcast
{
    /// <summary>
    /// Runs <paramref name="run"/> for every target, <paramref name="concurrency"/> at a time. <paramref name="started"/> and
    /// <paramref name="finished"/> are called (on the pool) per target; cancelling stops the running ones and marks the rest cancelled.
    /// </summary>
    public static async Task RunAsync<T>(IReadOnlyList<T> targets, int concurrency, Func<T, CancellationToken, Task<SshExecResult>> run,
        Action<T> started, Action<T, BroadcastOutcome> finished, CancellationToken ct = default)
    {
        using var slots = new SemaphoreSlim(Math.Max(1, concurrency));
        await Task.WhenAll(targets.Select(async t =>
        {
            try { await slots.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                finished(t, new BroadcastOutcome(BroadcastState.Cancelled, null, "", "", TimeSpan.Zero));
                return;
            }
            if (ct.IsCancellationRequested) // a slot freed by the cancel itself, before this waiter heard of it
            {
                slots.Release();
                finished(t, new BroadcastOutcome(BroadcastState.Cancelled, null, "", "", TimeSpan.Zero));
                return;
            }
            var clock = Stopwatch.StartNew();
            try
            {
                started(t);
                var r = await run(t, ct).ConfigureAwait(false);
                finished(t, new BroadcastOutcome(r.Succeeded ? BroadcastState.Succeeded : BroadcastState.Failed, r.ExitCode, r.Output, r.Error, clock.Elapsed));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                finished(t, new BroadcastOutcome(BroadcastState.Cancelled, null, "", "", clock.Elapsed));
            }
            catch (Exception ex) when (SshConnections.IsConnectError(ex))
            {
                finished(t, new BroadcastOutcome(BroadcastState.Error, null, "", SshConnections.Describe(ex), clock.Elapsed));
            }
            finally { slots.Release(); }
        })).ConfigureAwait(false);
    }
}
