using System.Globalization;
using System.Net.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Plugins;
using PostFree.Core.Storage;
using PostFree.Plugins;

namespace PostFree.Desktop.ViewModels;

/// <summary>A declared importer, from the manifest. Listing these runs no plugin code.</summary>
public sealed record DeclaredImporter(string PluginId, string PluginName, string Id, string Title, IReadOnlyList<string> FileExtensions);

public sealed partial class PluginService
{
    /// <summary>Generous, because the user started it and can cancel: a large file through a slow format is a fair use of a few minutes.</summary>
    internal static readonly TimeSpan ImportBudget = TimeSpan.FromMinutes(5);

    /// <summary>Extensions the built-in importers read by content. A plugin may claim them too, for the files they don't recognize.</summary>
    static readonly string[] BuiltInExtensions = [".json", ".yaml", ".yml", ".txt"];

    DeclaredImporter[]? _importers;

    /// <summary>In plugin id order, so which plugin gets an extension two of them claim is stable.</summary>
    public IReadOnlyList<DeclaredImporter> Importers => _importers ??=
    [
        .. Active.OrderBy(e => e.Id, StringComparer.Ordinal)
            .SelectMany(e => e.Manifest!.Contributions.Importers.Select(i => new DeclaredImporter(e.Id, e.Manifest.Name, i.Id, i.Title, i.FileExtensions))),
    ];

    /// <summary>The importer for this file name, by extension.</summary>
    // NOTE: the first plugin claiming an extension wins, with no way to choose. Upgrade path: ask in the import flow when several claim one file.
    public DeclaredImporter? ImporterFor(string path)
    {
        if (Importers.Count == 0) return null;
        var name = Path.GetFileName(path);
        return Importers.FirstOrDefault(i => i.FileExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The open dialog's filter with one entry per plugin importer, ahead of "All files".</summary>
    public string ImportFilter(string builtIn)
    {
        if (Importers.Count == 0) return builtIn;
        var plugins = string.Concat(Importers.Select(i =>
        {
            var patterns = string.Join(';', i.FileExtensions.Select(e => "*" + e));
            return $"{i.Title.Replace('|', '/')} ({patterns})|{patterns}|";
        }));
        // First, because the dialog opens on it: a plugin's files show without the user having to change the filter.
        var parts = builtIn.Split('|');
        var known = parts.Where((part, i) => i % 2 == 1 && part != "*.*").Concat(Importers.SelectMany(i => i.FileExtensions.Select(e => "*" + e))).Distinct(StringComparer.OrdinalIgnoreCase);
        var patterns = string.Join(';', known);
        return $"All supported files ({patterns})|{patterns}|" + builtIn.Insert(builtIn.LastIndexOf("All files|", StringComparison.Ordinal), plugins);
    }

    /// <summary>Imports the file with its plugin importer and writes the result through <paramref name="store"/>. Null when a built-in format should read it instead. Runs off the UI thread.
    /// The plugin gets the file's path and returns data; it is never handed the store or the workspace, and what it returns is checked before anything is written.</summary>
    /// <exception cref="InvalidDataException">The importer failed, overran or returned something unacceptable. The message is for the user, and nothing was written.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled. Nothing was written.</exception>
    internal async Task<ImportResult?> ImportAsync(DeclaredImporter declared, WorkspaceStore store, Workspace ws, string path, CancellationToken ct)
    {
        if (BuiltInExtensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            && ImportDetector.Detect(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), path) != ImportFormat.Unknown) return null;

        var activation = await Runtime.ActivateAsync(declared.PluginId, ct).ConfigureAwait(false);
        if (!activation.Succeeded) throw new InvalidDataException($"The plugin \"{declared.PluginName}\" could not start: {activation.Fault}");
        if (!activation.Importers.TryGetValue(declared.Id, out var importer)) throw new InvalidDataException($"The plugin \"{declared.PluginName}\" did not register its importer \"{declared.Title}\".");

        var source = new PluginImportSource { FilePath = Path.GetFullPath(path) };
        var call = await Runtime.InvokeAsync<PluginImportResult>(declared.PluginId, "The import", ImportBudget,
            async token => PluginImportCheck.Snapshot(await importer.ImportAsync(source, token).ConfigureAwait(false)), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!call.Succeeded) throw new InvalidDataException($"The plugin \"{declared.PluginName}\": {call.Error}");
        return PluginImportCheck.Write(store, ws, call.Value!);
    }
}

/// <summary>Nothing an importer returns is trusted. It is copied and checked before anything is written, and written only through <see cref="WorkspaceStore"/>, which makes every name safe for a path.</summary>
static class PluginImportCheck
{
    internal const int MaxDepth = 16, MaxItems = 100_000, MaxNameLength = 200, MaxMethodLength = 32, MaxUrlLength = 64 * 1024, MaxHeaders = 500, MaxHeaderLength = 64 * 1024,
        MaxBodyLength = 32 * 1024 * 1024, MaxWarnings = 100, MaxWarningLength = 500;
    internal const long MaxTotalLength = 512L * 1024 * 1024;

    /// <summary>The result as host-owned arrays, checked. Runs inside the budget, so a plugin's own list type that hangs or throws while it is read is contained like any other plugin code,
    /// and it can't change anything after the check. A cycle stops at the depth limit, and the same folder listed over and over at the item limit.</summary>
    internal static PluginImportResult Snapshot(PluginImportResult? result)
    {
        if (result is null) throw new InvalidDataException("it returned nothing.");
        var budget = new Budget();
        PluginImportFolder[] collections = [.. result.Collections.Select(c => Folder(c, 1, budget))];
        if (collections.Length == 0) throw new InvalidDataException("it found nothing to import.");
        string[] warnings = [.. result.Warnings.Take(MaxWarnings).Select(w => Clean(w ?? ""))];
        return new() { Collections = collections, Warnings = warnings };
    }

    /// <summary>One request, copied and checked by the same rules.</summary>
    internal static PluginImportRequest Snapshot(PluginImportRequest? request) => Request(request, new Budget());

    sealed class Budget
    {
        int _items;
        long _length;

        public void Item()
        {
            if (++_items > MaxItems) throw new InvalidDataException($"it returned more than {MaxItems:N0} items.");
        }

        public void Length(int length)
        {
            if ((_length += length) > MaxTotalLength) throw new InvalidDataException($"it returned more than {MaxTotalLength / 1024 / 1024:N0} MB of text.");
        }
    }

    static PluginImportFolder Folder(PluginImportFolder? folder, int depth, Budget budget)
    {
        if (folder is null) throw new InvalidDataException("it returned an empty folder entry.");
        if (depth > MaxDepth) throw new InvalidDataException($"its folders are nested deeper than {MaxDepth} levels.");
        budget.Item();
        var name = Name(folder.Name, budget);
        // Item by item, so a list that never ends stops at the item limit.
        return new()
        {
            Name = name,
            Folders = [.. folder.Folders.Select(f => Folder(f, depth + 1, budget))],
            Requests = [.. folder.Requests.Select(r => Request(r, budget))],
        };
    }

    static PluginImportRequest Request(PluginImportRequest? request, Budget budget)
    {
        if (request is null) throw new InvalidDataException("it returned an empty request entry.");
        budget.Item();
        var name = Name(request.Name, budget);
        if (request.Method is not { Length: > 0 and <= MaxMethodLength } method) throw new InvalidDataException($"the request \"{name}\" has no usable method.");
        try { _ = new HttpMethod(method); }
        catch (FormatException) { throw new InvalidDataException($"the request \"{name}\" has an invalid method."); }
        if (request.Url is not { Length: <= MaxUrlLength } url || HasControl(url)) throw new InvalidDataException($"the request \"{name}\" has an unusable URL.");
        PluginHeader[] headers = [.. request.Headers.Take(MaxHeaders + 1)];
        if (headers.Length > MaxHeaders) throw new InvalidDataException($"the request \"{name}\" has more than {MaxHeaders} headers.");
        foreach (var (key, value) in headers)
        {
            if (string.IsNullOrWhiteSpace(key) || value is null || key.Length > MaxHeaderLength || value.Length > MaxHeaderLength || HasLineBreak(key) || HasLineBreak(value))
                throw new InvalidDataException($"the request \"{name}\" has an unusable header.");
            budget.Length(key.Length + value.Length);
        }
        if (request.Body is { Length: > MaxBodyLength }) throw new InvalidDataException($"the request \"{name}\" has a body over {MaxBodyLength / 1024 / 1024} MB.");
        budget.Length(url.Length + (request.Body?.Length ?? 0));
        return new() { Name = name, Method = method.ToUpperInvariant(), Url = url, Headers = headers, Body = request.Body };
    }

    /// <summary>A name becomes shown text and, made safe by <see cref="WorkspaceStore"/>, a file name. Control and formatting characters could disguise it. A folder called .git would be taken for a repository.</summary>
    static string Name(string? name, Budget budget)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("it returned an item with no name.");
        if (name.Length > MaxNameLength) throw new InvalidDataException($"it returned a name over {MaxNameLength} characters.");
        if (name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)) throw new InvalidDataException("it returned a name with control or formatting characters.");
        if (name.Trim().TrimEnd('.').Equals(".git", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("it returned an item named .git.");
        budget.Length(name.Length);
        return name;
    }

    static bool HasControl(string text) => text.Any(char.IsControl);

    static bool HasLineBreak(string text) => text.AsSpan().ContainsAny('\r', '\n', '\0');

    /// <summary>A warning is only ever shown, so it is tidied rather than refused.</summary>
    static string Clean(string warning)
    {
        var text = new string([.. warning.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? ' ' : c)]);
        return text.Length <= MaxWarningLength ? text : text[..MaxWarningLength] + "…";
    }

    /// <summary>Every file is written once, after the whole tree is built, and removed again on failure, as <see cref="ImportDetector.Import"/> does.</summary>
    internal static ImportResult Write(WorkspaceStore store, Workspace ws, PluginImportResult data)
    {
        var result = new ImportResult();
        List<Folder> before = [.. ws.Collections];
        try
        {
            store.WriteBatched(() =>
            {
                foreach (var collection in data.Collections)
                {
                    var created = store.CreateCollection(ws, collection.Name);
                    result.Collections.Add(created);
                    Fill(store, created, collection);
                }
            });
        }
        catch (Exception ex)
        {
            foreach (var c in ws.Collections.Except(before).ToList()) store.Delete(ws, c);
            throw new InvalidDataException("The result could not be written: " + ex.Message, ex);
        }
        result.Warnings.AddRange(data.Warnings);
        return result;
    }

    static void Fill(WorkspaceStore store, Folder parent, PluginImportFolder source)
    {
        foreach (var folder in source.Folders) Fill(store, store.CreateFolder(parent, folder.Name), folder);
        foreach (var request in source.Requests)
        {
            var item = store.CreateRequest(parent, request.Name);
            Fill(item, request);
            store.Save(item);
        }
    }

    internal static RequestItem ToItem(PluginImportRequest request)
    {
        var item = new RequestItem { Name = request.Name };
        Fill(item, request);
        return item;
    }

    static void Fill(RequestItem item, PluginImportRequest request)
    {
        item.Method = request.Method;
        item.Url = request.Url;
        item.Headers = [.. request.Headers.Select(h => new KeyValue { Key = h.Name, Value = h.Value })];
        if (request.Body is not { Length: > 0 } body) return;
        item.Body.Raw = body;
        item.Body.Mode = request.Headers.Any(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && h.Value.Contains("json", StringComparison.OrdinalIgnoreCase)) ? BodyMode.Json : BodyMode.Raw;
    }
}
