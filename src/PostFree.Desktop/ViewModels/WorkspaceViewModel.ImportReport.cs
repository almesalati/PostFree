using System.Text;
using PostFree.Core.Import;
using PostFree.Core.Model;
using static PostFree.Desktop.ViewModels.WorkspaceHomeViewModel;

namespace PostFree.Desktop.ViewModels;

/// <summary>What became of one imported file. <see cref="Result"/> is null when nothing was added from it: <see cref="Error"/> says why.</summary>
/// <param name="Plugin">The plugin that read the file, when no built-in format did.</param>
/// <param name="Copies">Names of its collections that the workspace already had.</param>
sealed record ImportedFile(string Name, ImportResult? Result, string? Error = null, string? Plugin = null, IReadOnlyList<string>? Copies = null);

/// <summary>The text shown after an import: the totals, then per file its format, what was added, where it went and what needs attention.</summary>
static class ImportReport
{
    // NOTE: the report is one text block, so each file lists at most this many notes. Upgrade path: a virtualized list.
    const int MaxNotes = 100, MaxNames = 10;

    public static string Title(IReadOnlyList<ImportedFile> files) =>
        files.All(f => f.Result is null) ? "Nothing was imported"
        : files.Any(f => f.Result is null) ? "Import finished, some files were not imported"
        : "Import finished";

    public static string Text(IReadOnlyList<ImportedFile> files)
    {
        var done = files.Select(f => f.Result).OfType<ImportResult>().ToList();
        var sb = new StringBuilder();
        if (done.Count > 0 && files.Count > 1)
            sb.Append($"Added {Added(done.Sum(r => r.Collections.Count), done.Sum(r => r.RequestCount), done.Sum(r => r.Environments.Count))} from {done.Count} of {files.Count} files.\n\n");
        // Files that failed come first: they are what the user has to act on.
        foreach (var file in files.OrderBy(f => f.Result is not null)) File(sb, file, done);
        return sb.ToString().TrimEnd();
    }

    static void File(StringBuilder sb, ImportedFile file, List<ImportResult> all)
    {
        if (file.Result is not { } r)
        {
            sb.Append(file.Error).Append("\n\n");
            return;
        }
        sb.Append($"{file.Name} ({file.Plugin ?? Format(r.Format)})\n");
        foreach (var c in r.Collections)
        {
            sb.Append($"• Collection \"{c.Name}\": {Plural(Count(c, f => f.Requests.Count), "request")}");
            if (Count(c, f => f.Folders.Count) is > 0 and var folders) sb.Append($" in {Plural(folders, "folder")}");
            if (c.Variables.Count > 0) sb.Append($", {Plural(c.Variables.Count, "variable")} (Variables in its menu)");
            sb.Append('\n');
        }
        foreach (var group in r.Environments.GroupBy(e => e.CollectionId))
        {
            var names = group.Select(e => $"\"{e.Name}\"").ToList();
            sb.Append(names.Count == 1 ? "• Environment " : "• Environments ").AppendJoin(", ", names.Take(MaxNames));
            if (names.Count > MaxNames) sb.Append($" and {names.Count - MaxNames} more");
            var owner = all.SelectMany(a => a.Collections).FirstOrDefault(c => c.Id == group.Key);
            sb.Append(group.Key is null ? ": shared by every collection" : $": only for \"{owner?.Name}\"");
            // Adopted as the collection's choice when it is the only one that came with it.
            if (owner is not null && r.Collections.Contains(owner)) sb.Append(names.Count == 1 ? ", already active there" : ", pick one in the toolbar");
            sb.Append('\n');
        }
        if (r.Secrets.Values.Sum(s => s.Count) is > 0 and var secrets)
            sb.Append($"• {Plural(secrets, "secret value")} kept on this computer only, not in the workspace files\n");
        foreach (var copy in file.Copies ?? [])
            sb.Append($"! You already had a collection named \"{copy}\". It was not changed; this is a second one.\n");
        foreach (var w in r.Warnings.Take(MaxNotes)) sb.Append($"! {w}\n");
        if (r.Warnings.Count > MaxNotes) sb.Append($"! … and {r.Warnings.Count - MaxNotes} more notes\n");
        sb.Append('\n');
    }

    static string Added(int collections, int requests, int environments)
    {
        List<string> parts = [];
        if (collections > 0) parts.Add(Plural(collections, "collection"));
        if (requests > 0) parts.Add(Plural(requests, "request"));
        if (environments > 0) parts.Add(Plural(environments, "environment"));
        return parts.Count < 2 ? string.Concat(parts) : string.Join(", ", parts[..^1]) + " and " + parts[^1];
    }

    static int Count(Folder f, Func<Folder, int> of) => of(f) + f.Folders.Sum(c => Count(c, of));

    static string Format(ImportFormat format) => format switch
    {
        ImportFormat.PostmanCollection => "Postman collection",
        ImportFormat.PostmanEnvironment => "Postman environment",
        ImportFormat.InsomniaV4 => "Insomnia v4 export",
        ImportFormat.InsomniaV5 => "Insomnia v5 file",
        ImportFormat.OpenApi => "OpenAPI 3 definition",
        ImportFormat.Swagger => "Swagger 2.0 definition",
        ImportFormat.Curl => "cURL command",
        _ => "unknown format",
    };
}
