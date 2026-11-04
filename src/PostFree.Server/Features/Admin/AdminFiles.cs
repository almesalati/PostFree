using System.Text;
using LibGit2Sharp;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;

namespace PostFree.Server.Features.Admin;

/// <summary>
/// Read-only browsing of the server's data: the workspace repos (<c>repos/</c>) and their mirrors (<c>mirrors/</c>). Paths are relative
/// to that virtual root with <c>/</c> separators. Confinement: no absolute paths, <c>.</c>, <c>..</c>, backslashes or drive colons; every
/// component under a root must be a real file or folder (no symlinks or junctions, which could lead out); the DataProtection key ring
/// and config or key files (<see cref="IsExcluded"/>) are hidden and refused.
/// NOTE: checked, then opened: a link swapped in between isn't caught, which needs write access to the data volume (and that already
/// reads everything). Open with O_NOFOLLOW per component if the volume is ever shared with less trusted writers.
/// </summary>
static class AdminFiles
{
    const int MaxEntries = 5000;
    const int MaxPreviewBytes = 512 * 1024;
    const int BinarySniffBytes = 8000;
    const string Repos = "repos", Mirrors = "mirrors";

    static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    static readonly string[] SecretExtensions = [".key", ".pem", ".pfx", ".p12", ".jks", ".keystore", ".kdbx", ".env"];
    static readonly string[] SecretNames = ["id_rsa", "id_ecdsa", "id_ed25519", ".git-credentials", ".netrc", "credentials", "secrets.json"];

    internal static void Map(RouteGroupBuilder g)
    {
        g.MapGet("/files", List).WithName("AdminListFiles");
        g.MapGet("/files/content", Content).WithName("AdminFileContent");
        g.MapGet("/files/download", Download).WithName("AdminDownloadFile");
    }

    static async Task<Results<Ok<AdminDirectoryDto>, NotFound, ValidationProblem>> List(
        IOptions<StorageOptions> storage, AppDbContext db, CancellationToken ct, string? path = null)
    {
        if (Parse(path, out var segments) is { } bad) return bad;
        var s = storage.Value;
        if (segments.Length == 0)
            return TypedResults.Ok(new AdminDirectoryDto("", [.. Roots(s).Select(r => Entry(new DirectoryInfo(r.Path), r.Name, r.Name, null))], false));
        if (Locate(s, segments) is not { } full || !Directory.Exists(full)) return TypedResults.NotFound();

        var rel = string.Join('/', segments);
        var names = segments.Length == 1
            ? await db.Workspaces.ToDictionaryAsync(w => w.Id, w => w.Name, ct)
            : WorkspaceIdOf(segments) is { } id ? await db.Workspaces.Where(w => w.Id == id).ToDictionaryAsync(w => w.Id, w => w.Name, ct) : [];
        var keys = Path.GetFullPath(s.KeysPath);

        var (entries, truncated) = await Task.Run(() =>
        {
            var list = new List<AdminFileEntryDto>();
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
            foreach (var e in new DirectoryInfo(full).EnumerateFileSystemInfos("*", options))
            {
                if (IsExcluded(e.Name) || IsUnder(e.FullName, keys)) continue;
                if (list.Count == MaxEntries) return (list, true);
                var workspace = segments.Length == 1 && WorkspaceIdOf([segments[0], e.Name]) is { } wid ? names.GetValueOrDefault(wid) : null;
                list.Add(Entry(e, e.Name, $"{rel}/{e.Name}", workspace));
            }
            return (list, false);
        }, ct);
        entries.Sort((a, b) => a.Kind != b.Kind ? a.Kind.CompareTo(b.Kind) : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        var workspaceName = WorkspaceIdOf(segments) is { } wsId ? names.GetValueOrDefault(wsId) : null;
        return TypedResults.Ok(new AdminDirectoryDto(rel, entries, truncated, workspaceName));
    }

    static async Task<Results<Ok<AdminFileContentDto>, NotFound, ValidationProblem>> Content(
        IOptions<StorageOptions> storage, CancellationToken ct, string? path = null)
    {
        if (Parse(path, out var segments) is { } bad) return bad;
        if (segments.Length == 0 || Locate(storage.Value, segments) is not { } full || !File.Exists(full)) return TypedResults.NotFound();
        var info = new FileInfo(full);
        var rel = string.Join('/', segments);

        if (GitObjectStore(segments, full) is { } store)
        {
            var note = await Task.Run(() => GitObjectNote(store.GitDir, store.Inside), ct);
            return TypedResults.Ok(new AdminFileContentDto(rel, info.Length, info.LastWriteTimeUtc, true, false, null, note));
        }

        var buffer = new byte[(int)Math.Min(info.Length, MaxPreviewBytes)];
        int read;
        await using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true))
            read = await fs.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        var binary = buffer.AsSpan(0, Math.Min(read, BinarySniffBytes)).Contains((byte)0);
        return TypedResults.Ok(new AdminFileContentDto(rel, info.Length, info.LastWriteTimeUtc, binary, info.Length > read,
            binary ? null : Encoding.UTF8.GetString(buffer, 0, read), binary ? "Binary file; download it to inspect." : null));
    }

    static Results<PhysicalFileHttpResult, NotFound, ValidationProblem> Download(IOptions<StorageOptions> storage, string? path = null)
    {
        if (Parse(path, out var segments) is { } bad) return bad;
        if (segments.Length == 0 || Locate(storage.Value, segments) is not { } full || !File.Exists(full)) return TypedResults.NotFound();
        return TypedResults.PhysicalFile(full, "application/octet-stream", Path.GetFileName(full), File.GetLastWriteTimeUtc(full));
    }

    // ---- Confinement ----

    static (string Name, string Path)[] Roots(StorageOptions s) => [(Repos, s.ReposRoot), (Mirrors, s.MirrorsRoot)];

    /// <summary>Syntax only: relative, <c>/</c>-separated, no empty, <c>.</c> or <c>..</c> segments. "" is the virtual root.</summary>
    internal static ValidationProblem? Parse(string? path, out string[] segments)
    {
        path = (path ?? "").TrimEnd('/');
        segments = path.Length == 0 ? [] : path.Split('/');
        return path.Length > 4096 || path.StartsWith('/') || Path.IsPathRooted(path) || path.IndexOfAny(['\\', '\0', ':', '*', '?']) >= 0 ||
               segments.Any(seg => seg is "" or "." or ".." || seg.Trim().Length == 0)
            ? Problems.Invalid("path", "Use a path relative to the data root with / separators and no . or .. segments.")
            : null;
    }

    /// <summary>The full path of a parsed path, or null when it is outside the roots, excluded, missing, or passes through a link.</summary>
    internal static string? Locate(StorageOptions s, string[] segments)
    {
        var root = Roots(s).FirstOrDefault(r => r.Name == segments[0]).Path;
        if (root is null) return null;
        var keys = Path.GetFullPath(s.KeysPath);
        var current = root;
        foreach (var seg in segments.AsSpan(1))
        {
            if (IsExcluded(seg)) return null;
            current = Path.Combine(current, seg);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null || IsUnder(current, keys)) return null;
        }
        var full = Path.GetFullPath(current);
        return full.Equals(root, PathComparison) || IsUnder(full, root) ? full : null; // belt and braces
    }

    static bool IsUnder(string path, string dir) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar, PathComparison) ||
        path.Equals(Path.TrimEndingDirectorySeparator(dir), PathComparison);

    /// <summary>Config, environment and key files: never listed or served, wherever they are.</summary>
    internal static bool IsExcluded(string name) =>
        name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".env", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("key-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || // DataProtection keys
        SecretExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) ||
        SecretNames.Any(n => name.StartsWith(n, StringComparison.OrdinalIgnoreCase));

    // ---- Workspaces and git ----

    /// <summary><c>repos/{id}.git/...</c> or <c>mirrors/{id}/...</c>.</summary>
    static Guid? WorkspaceIdOf(string[] segments) => segments switch
    {
        [Repos, var repo, ..] when repo.EndsWith(".git", StringComparison.Ordinal) && Guid.TryParse(repo[..^4], out var id) => id,
        [Mirrors, var mirror, ..] when Guid.TryParse(mirror, out var id) => id,
        _ => null,
    };

    /// <summary>The git dir and the path inside its <c>objects</c> folder, when the file is in a repo's object store.</summary>
    static (string GitDir, string[] Inside)? GitObjectStore(string[] segments, string full)
    {
        for (var i = 2; i < segments.Length - 1; i++)
        {
            if (segments[i] != "objects" || !segments[i - 1].EndsWith(".git", StringComparison.Ordinal)) continue;
            var gitDir = full;
            for (var up = segments.Length - i; up > 0; up--) gitDir = Path.GetDirectoryName(gitDir)!;
            return (gitDir, segments[(i + 1)..]);
        }
        return null;
    }

    static string GitObjectNote(string gitDir, string[] rest)
    {
        const string compressed = "Git objects are compressed; shown as metadata only.";
        if (rest is [{ Length: 2 } dir, { Length: 38 } file] && ObjectId.TryParse(dir + file, out var id))
        {
            try
            {
                using var repo = new Repository(gitDir);
                var meta = repo.ObjectDatabase.RetrieveObjectMetadata(id);
                return $"Git {meta.Type.ToString().ToLowerInvariant()} {id.Sha}, {meta.Size:N0} bytes uncompressed. {compressed}";
            }
            catch (LibGit2SharpException) { } // unreadable or not an object: fall back to the generic note
        }
        var kind = Path.GetExtension(rest[^1]) switch
        {
            ".pack" => "Git pack file.",
            ".idx" => "Git pack index.",
            ".rev" => "Git pack reverse index.",
            _ => "Git object store file.",
        };
        return $"{kind} {compressed}";
    }

    static AdminFileEntryDto Entry(FileSystemInfo e, string name, string path, string? workspace)
    {
        var kind = !e.Exists ? AdminFileKind.Directory // a root not created yet
            : e.Attributes.HasFlag(FileAttributes.ReparsePoint) ? AdminFileKind.Link
            : e is DirectoryInfo ? AdminFileKind.Directory : AdminFileKind.File;
        return new(name, path, kind, kind == AdminFileKind.File ? ((FileInfo)e).Length : 0,
            e.Exists ? e.LastWriteTimeUtc : DateTimeOffset.MinValue, workspace);
    }
}
