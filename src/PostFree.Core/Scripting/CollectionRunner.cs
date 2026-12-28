using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Scripting;

/// <param name="Iterations">0 = one per data row (or 1 without data). Past the last row, the last row repeats.</param>
public sealed record CollectionRunOptions(
    int Iterations = 0,
    IReadOnlyList<IReadOnlyDictionary<string, string>>? Data = null,
    int DelayMs = 0,
    bool StopOnError = false);

public sealed record CollectionRunSummary(IReadOnlyList<RunResult> Results, TimeSpan Duration)
{
    public int TotalTests => Results.Sum(r => r.Tests.Count);
    public int PassedTests => Results.Sum(r => r.Tests.Count(t => t.Passed));
    public int FailedTests => TotalTests - PassedTests;
    public int Errors => Results.Count(r => r.Error is not null);
}

/// <summary>Sends one request of a run through <paramref name="runner"/>: how the app puts plugin hooks around it.</summary>
public delegate Task<RunResult> RunSend(RequestRunner runner, RequestItem request, VariableContext vars, CancellationToken ct);

/// <summary>Runs a collection or folder like Postman's runner. One <see cref="VariableContext"/> spans the whole run, so script changes persist across requests.</summary>
/// <param name="send">Null sends each request with the runner alone.</param>
public sealed class CollectionRunner(RequestRunner runner, RunSend? send = null)
{
    public async Task<CollectionRunSummary> RunAsync(Folder folder, VariableContext vars, CollectionRunOptions? options = null,
        IProgress<RunResult>? progress = null, CancellationToken ct = default)
    {
        options ??= new();
        var order = Order(folder);
        var data = options.Data ?? [];
        var iterations = options.Iterations > 0 ? options.Iterations : Math.Max(1, data.Count);
        var results = new List<RunResult>();
        var sw = Stopwatch.StartNew();

        for (var it = 0; it < iterations; it++)
        {
            vars.Data.Clear();
            (vars.Iteration, vars.IterationCount) = (it, iterations);
            if (data.Count > 0)
                foreach (var (k, v) in data[Math.Min(it, data.Count - 1)]) vars.Data[k] = v;

            for (var i = 0; i < order.Count;)
            {
                ct.ThrowIfCancellationRequested();
                if (results.Count > 0 && options.DelayMs > 0) await Task.Delay(options.DelayMs, ct).ConfigureAwait(false);
                var r = await (send is null ? runner.RunAsync(order[i], vars, ct) : send(runner, order[i], vars, ct)).ConfigureAwait(false) with { Iteration = it };
                results.Add(r);
                progress?.Report(r);
                if (options.StopOnError && r.Error is not null && !r.Skipped) return new(results, sw.Elapsed);
                // setNextRequest: jump by name; null or unknown name ends this iteration.
                i = !r.HasNextRequest ? i + 1 : r.NextRequest is { } next ? IndexOrEnd(order, next) : order.Count;
            }
        }
        return new(results, sw.Elapsed);
    }

    static int IndexOrEnd(List<RequestItem> order, string name) => order.FindIndex(r => r.Name == name) is var i and >= 0 ? i : order.Count;

    /// <summary>Depth-first in Seq order: a folder's requests, then its subfolders. Non-HTTP requests are skipped.</summary>
    public static List<RequestItem> Order(Folder folder) =>
    [
        .. folder.Requests.OrderBy(r => r.Seq).Where(r => r.Kind is RequestKind.Http or RequestKind.GraphQL),
        .. folder.Folders.OrderBy(f => f.Seq).SelectMany(Order),
    ];

    /// <summary>CSV with a header row; supports quoted fields, "" escapes and newlines inside quotes.</summary>
    public static List<Dictionary<string, string>> ParseCsv(string text)
    {
        List<List<string>> rows = [];
        List<string> row = [];
        var field = new StringBuilder();
        var quoted = false;
        text = text.TrimStart('﻿');
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = [];
            }
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
        rows.RemoveAll(r => r is [""]);
        if (rows.Count == 0) return [];

        var header = rows[0];
        return [.. rows.Skip(1).Select(r =>
        {
            Dictionary<string, string> d = [];
            for (var i = 0; i < header.Count; i++) d[header[i]] = i < r.Count ? r[i] : "";
            return d;
        })];
    }

    /// <summary>A JSON array of objects; non-string values keep their JSON text.</summary>
    public static List<Dictionary<string, string>> ParseJsonData(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return [.. doc.RootElement.EnumerateArray().Select(o => o.EnumerateObject().ToDictionary(
            p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText()))];
    }
}

/// <summary>Runs a monitor once. Shared by the server and the desktop app.</summary>
public static class MonitorRunner
{
    /// <param name="envValues">Local current values (incl. secrets) for an environment id, or null.</param>
    /// <param name="storedTokens">Locally stored OAuth2 tokens (<see cref="VariableContext.StoredTokens"/>); the server has none.</param>
    /// <param name="send">See <see cref="CollectionRunner"/>; the server passes none.</param>
    public static async Task<CollectionRunSummary> RunAsync(Workspace ws, MonitorModel monitor,
        Func<Guid, IReadOnlyDictionary<string, string>?> envValues, HttpEngine http, CancellationToken ct = default,
        Func<Guid, OAuth2Token?>? storedTokens = null, RunSend? send = null)
    {
        var collection = ws.Collections.FirstOrDefault(c => c.Id == monitor.CollectionId)
            ?? throw new InvalidOperationException($"Monitor '{monitor.Name}': collection {monitor.CollectionId} not found.");
        var folder = monitor.FolderId is not { } folderId ? collection
            : ws.AllItems().OfType<Folder>().FirstOrDefault(f => f.Id == folderId && f.Collection == collection)
              ?? throw new InvalidOperationException($"Monitor '{monitor.Name}': folder {folderId} not found.");
        var env = ws.Environments.FirstOrDefault(e => e.Id == monitor.EnvironmentId);
        var vars = VariableContext.For(ws, folder, env, env is null ? null : envValues(env.Id));
        vars.StoredTokens = storedTokens;
        return await new CollectionRunner(new RequestRunner(http), send).RunAsync(folder, vars, ct: ct).ConfigureAwait(false);
    }
}
