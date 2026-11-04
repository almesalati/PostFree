using System.Globalization;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace PostFree.Core.Ssh;

public enum RemoteEntryKind { File, Directory, Link, Other }

/// <summary>A file or folder on a host. <see cref="Mode"/> holds the permission bits (07777); ids are numeric (SFTP v3 has no names).</summary>
public sealed record RemoteEntry(string Name, string Path, RemoteEntryKind Kind, long Size, DateTime ModifiedUtc, int Mode, int UserId, int GroupId)
{
    public bool IsDirectory => Kind == RemoteEntryKind.Directory;
    public bool IsHidden => Name.StartsWith('.');

    /// <summary>"drwxr-xr-x".</summary>
    public string Permissions => RemotePermissions.Format(Mode, Kind);

    // NOTE: owner and group are the numeric ids: SFTP v3 (OpenSSH) sends no names and SSH.NET drops the "longname" listing column.
    // Upgrade path: resolve ids once per host with `getent passwd` / `getent group` over SshExec.
    public string Owner => UserId == GroupId ? UserId.ToString(CultureInfo.InvariantCulture) : $"{UserId}:{GroupId}";

    /// <summary>What the file last was when read (size and modified time), for the edit-in-place check.</summary>
    public RemoteStamp Stamp => new(Size, ModifiedUtc);
}

/// <summary>A remote file's size and modified time: a save writes only over the version it was opened from.</summary>
public readonly record struct RemoteStamp(long Size, DateTime ModifiedUtc);

/// <summary>POSIX paths on the host ('/' separated; never the local separator).</summary>
public static class RemotePath
{
    public static string Combine(string dir, string name) =>
        name.StartsWith('/') ? Normalize(name) : Normalize(dir.EndsWith('/') ? dir + name : dir + "/" + name);

    /// <summary>"/a/b" → "/a"; "/" stays "/".</summary>
    public static string Parent(string path)
    {
        path = Normalize(path);
        var at = path.LastIndexOf('/');
        return at <= 0 ? "/" : path[..at];
    }

    public static string Name(string path)
    {
        path = Normalize(path);
        return path == "/" ? "/" : path[(path.LastIndexOf('/') + 1)..];
    }

    /// <summary>Absolute, single slashes, no "." or ".." segments, no trailing slash: "/var//log/./x/../" → "/var/log". A relative path is taken from "/".</summary>
    public static string Normalize(string path)
    {
        List<string> parts = [];
        foreach (var part in path.Trim().Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    /// <summary>The breadcrumb: "/" then each folder down to <paramref name="path"/>, with its full path.</summary>
    public static IReadOnlyList<(string Name, string Path)> Segments(string path)
    {
        path = Normalize(path);
        List<(string, string)> list = [("/", "/")];
        var at = 0;
        while (at < path.Length - 1)
        {
            var next = path.IndexOf('/', at + 1);
            if (next < 0) next = path.Length;
            list.Add((path[(at + 1)..next], path[..next]));
            at = next;
        }
        return list;
    }

    /// <summary>"report.txt" → "report (1).txt", "report (2).txt"… the first name <paramref name="taken"/> says is free.</summary>
    public static string FreeName(string name, Func<string, bool> taken)
    {
        if (!taken(name)) return name;
        var dot = name.LastIndexOf('.');
        var (stem, ext) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        for (var i = 1; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!taken(candidate)) return candidate;
        }
    }

    /// <summary>A path quoted for a POSIX shell: <c>'it'\''s'</c>.</summary>
    public static string Quote(string path) => "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}

/// <summary>Permission bits as ls shows them, and as octal.</summary>
public static class RemotePermissions
{
    public static string Format(int mode, RemoteEntryKind kind)
    {
        Span<char> s = stackalloc char[10];
        s[0] = kind switch { RemoteEntryKind.Directory => 'd', RemoteEntryKind.Link => 'l', RemoteEntryKind.Other => 's', _ => '-' };
        const string rwx = "rwxrwxrwx";
        for (var i = 0; i < 9; i++) s[i + 1] = (mode & (1 << (8 - i))) != 0 ? rwx[i] : '-';
        if ((mode & 0x800) != 0) s[3] = s[3] == 'x' ? 's' : 'S'; // setuid
        if ((mode & 0x400) != 0) s[6] = s[6] == 'x' ? 's' : 'S'; // setgid
        if ((mode & 0x200) != 0) s[9] = s[9] == 'x' ? 't' : 'T'; // sticky
        return new string(s);
    }

    /// <summary>"0755".</summary>
    public static string Octal(int mode) => Convert.ToString(mode & 0xFFF, 8).PadLeft(4, '0');

    /// <summary>"755" or "0755" → 0x1ED; null when it isn't octal digits (at most four).</summary>
    public static int? ParseOctal(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 4) return null;
        var mode = 0;
        foreach (var c in text)
        {
            if (c is < '0' or > '7') return null;
            mode = mode * 8 + (c - '0');
        }
        return mode;
    }
}

/// <summary>
/// File operations on a host, as the file explorer and the transfer queue use them. <see cref="SftpRemoteFiles"/> is the real one;
/// tests use an in-memory one. Every method may be called from any thread and does its work on the pool.
/// </summary>
public interface IRemoteFiles : IDisposable
{
    /// <summary>Where the session started (the user's home directory).</summary>
    string Home { get; }

    /// <summary>The folder's entries (without "." and ".."), unsorted.</summary>
    Task<IReadOnlyList<RemoteEntry>> ListAsync(string dir, CancellationToken ct = default);

    /// <summary>The entry at <paramref name="path"/> (links followed); null when nothing is there.</summary>
    Task<RemoteEntry?> StatAsync(string path, CancellationToken ct = default);

    Task CreateDirectoryAsync(string path, CancellationToken ct = default);

    /// <summary>Creates an empty file (fails when one exists).</summary>
    Task CreateFileAsync(string path, CancellationToken ct = default);

    /// <summary>Renames or moves; <paramref name="overwrite"/> replaces an existing target (atomically where the server can).</summary>
    Task RenameAsync(string from, string to, bool overwrite, CancellationToken ct = default);

    /// <summary>Deletes a file, or a folder with everything in it.</summary>
    Task DeleteAsync(RemoteEntry entry, CancellationToken ct = default);

    Task ChmodAsync(string path, int mode, CancellationToken ct = default);

    /// <summary>Writes <paramref name="source"/> to <paramref name="path"/> (created or truncated); <paramref name="progress"/> gets the bytes sent so far.</summary>
    Task UploadAsync(Stream source, string path, Action<long>? progress, CancellationToken ct = default);

    /// <summary>Reads <paramref name="path"/> into <paramref name="target"/>; <paramref name="progress"/> gets the bytes received so far.</summary>
    Task DownloadAsync(string path, Stream target, Action<long>? progress, CancellationToken ct = default);
}

/// <summary><see cref="IRemoteFiles"/> over an SFTP session (<see cref="SshConnections.OpenSftpAsync"/>); disposing it ends the session.</summary>
public sealed class SftpRemoteFiles(SftpLease lease) : IRemoteFiles
{
    readonly SftpClient _sftp = lease.Client;

    public string Home { get; } = lease.Client.WorkingDirectory;

    public static async Task<SftpRemoteFiles> OpenAsync(SshConnections connections, SshTarget target, CancellationToken ct = default) =>
        new(await connections.OpenSftpAsync(target, ct).ConfigureAwait(false));

    static RemoteEntry Entry(string name, string path, SftpFileAttributes a) => new(name, path,
        a.IsDirectory ? RemoteEntryKind.Directory : a.IsSymbolicLink ? RemoteEntryKind.Link : a.IsRegularFile ? RemoteEntryKind.File : RemoteEntryKind.Other,
        a.Size, a.LastWriteTimeUtc, ModeOf(a), a.UserId, a.GroupId);

    static int ModeOf(SftpFileAttributes a)
    {
        var mode = 0;
        foreach (var (on, bit) in (ReadOnlySpan<(bool, int)>)[(a.OwnerCanRead, 0x100), (a.OwnerCanWrite, 0x80), (a.OwnerCanExecute, 0x40),
            (a.GroupCanRead, 0x20), (a.GroupCanWrite, 0x10), (a.GroupCanExecute, 0x8), (a.OthersCanRead, 0x4), (a.OthersCanWrite, 0x2),
            (a.OthersCanExecute, 0x1), (a.IsUIDBitSet, 0x800), (a.IsGroupIDBitSet, 0x400), (a.IsStickyBitSet, 0x200)])
            if (on) mode |= bit;
        return mode;
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string dir, CancellationToken ct = default)
    {
        List<RemoteEntry> list = [];
        await foreach (var f in _sftp.ListDirectoryAsync(dir, ct).ConfigureAwait(false))
            if (f.Name is not ("." or "..")) list.Add(Entry(f.Name, RemotePath.Combine(dir, f.Name), f.Attributes));
        return list;
    }

    public async Task<RemoteEntry?> StatAsync(string path, CancellationToken ct = default)
    {
        try { return Entry(RemotePath.Name(path), RemotePath.Normalize(path), await _sftp.GetAttributesAsync(path, ct).ConfigureAwait(false)); }
        catch (SftpPathNotFoundException) { return null; }
    }

    public Task CreateDirectoryAsync(string path, CancellationToken ct = default) => _sftp.CreateDirectoryAsync(path, ct);

    public async Task CreateFileAsync(string path, CancellationToken ct = default)
    {
        var stream = await _sftp.OpenAsync(path, FileMode.CreateNew, FileAccess.Write, ct).ConfigureAwait(false);
        await stream.DisposeAsync().ConfigureAwait(false);
    }

    public Task RenameAsync(string from, string to, bool overwrite, CancellationToken ct = default) => Task.Run(async () =>
    {
        if (!overwrite)
        {
            await _sftp.RenameFileAsync(from, to, ct).ConfigureAwait(false);
            return;
        }
        try { _sftp.RenameFile(from, to, isPosix: true); } // posix-rename@openssh.com: replaces the target atomically
        catch (SshException) when (!ct.IsCancellationRequested)
        {
            // NOTE: a server without posix-rename gets delete-then-rename: for a moment the file is missing. Rare outside OpenSSH.
            if (await _sftp.ExistsAsync(to, ct).ConfigureAwait(false)) await _sftp.DeleteFileAsync(to, ct).ConfigureAwait(false);
            await _sftp.RenameFileAsync(from, to, ct).ConfigureAwait(false);
        }
    }, ct);

    public async Task DeleteAsync(RemoteEntry entry, CancellationToken ct = default)
    {
        if (!entry.IsDirectory)
        {
            await _sftp.DeleteFileAsync(entry.Path, ct).ConfigureAwait(false);
            return;
        }
        foreach (var child in await ListAsync(entry.Path, ct).ConfigureAwait(false)) await DeleteAsync(child, ct).ConfigureAwait(false);
        await _sftp.DeleteDirectoryAsync(entry.Path, ct).ConfigureAwait(false);
    }

    // SSH.NET takes the octal digits as a decimal number (0755 → 755) and only the rwx bits.
    // NOTE: setuid, setgid and sticky stay as they were on the file (SSH.NET's ChangePermissions doesn't set them). Upgrade path:
    // SetAttributes with the special-bit properties of SftpFileAttributes.
    public Task ChmodAsync(string path, int mode, CancellationToken ct = default) =>
        Task.Run(() => _sftp.ChangePermissions(path, short.Parse(Convert.ToString(mode & 0x1FF, 8), CultureInfo.InvariantCulture)), ct);

    public Task UploadAsync(Stream source, string path, Action<long>? progress, CancellationToken ct = default) =>
        _sftp.UploadFileAsync(source, path, progress is null ? null : new Progress<UploadFileProgressReport, long>(r => (long)r.TotalBytesUploaded, progress), ct);

    public Task DownloadAsync(string path, Stream target, Action<long>? progress, CancellationToken ct = default) =>
        _sftp.DownloadFileAsync(path, target, progress is null ? null : new Progress<DownloadFileProgressReport, long>(r => (long)r.TotalBytesDownloaded, progress), ct);

    /// <summary>Reports synchronously on the reporting thread (no SynchronizationContext post per chunk, as <see cref="System.Progress{T}"/> does).</summary>
    sealed class Progress<TReport, T>(Func<TReport, T> map, Action<T> report) : IProgress<TReport>
    {
        public void Report(TReport value) => report(map(value));
    }

    public void Dispose() => lease.Dispose();
}

/// <summary>Opening and saving a remote text file in the editor: size cap, binary check, and a save that only replaces what was opened.</summary>
public static class RemoteText
{
    /// <summary>Files larger than this open with a warning instead (the editor would be slow, and it's rarely a config file).</summary>
    public const long MaxSize = 5 * 1024 * 1024;

    /// <summary>A NUL in the first 8000 bytes (git's rule) means binary.</summary>
    public static bool LooksBinary(ReadOnlySpan<byte> data) => data[..Math.Min(data.Length, 8000)].Contains((byte)0);

    /// <summary>The text of <paramref name="data"/> (UTF-8; a BOM is noted so a save writes it back).</summary>
    public static (string Text, bool Bom) Decode(ReadOnlySpan<byte> data)
    {
        var bom = data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]);
        return (Encoding.UTF8.GetString(bom ? data[3..] : data), bom);
    }

    public static byte[] Encode(string text, bool bom) => bom ? [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)] : Encoding.UTF8.GetBytes(text);

    /// <summary>Did the file change since <paramref name="opened"/> (gone, another size, another modified time)?</summary>
    // NOTE: SFTP v3 sends modified times in whole seconds, so a same-size change within the second of the open goes unseen. Upgrade
    // path: also compare a hash (sha256sum over SshExec) when the stamp matches and the file is small.
    public static bool Changed(RemoteStamp opened, RemoteEntry? now) => now is null || now.Stamp != opened;

    /// <summary>
    /// Writes <paramref name="data"/> to <paramref name="path"/> atomically: uploaded beside it under a temporary name, given the original's
    /// permissions, then renamed over it. Returns the file as it is after the write.
    /// </summary>
    public static async Task<RemoteEntry> WriteAtomicAsync(IRemoteFiles files, string path, byte[] data, int? mode, CancellationToken ct = default)
    {
        // NOTE: the renamed file is owned by the signed-in user (SFTP can't chown as non-root), so saving someone else's file through a
        // group's write permission changes its owner. Upgrade path: write in place (truncate + write) when the owner differs.
        var temp = RemotePath.Combine(RemotePath.Parent(path), $".{RemotePath.Name(path)}.pf-{Guid.NewGuid().ToString("N")[..8]}.tmp");
        using (var source = new MemoryStream(data, writable: false)) await files.UploadAsync(source, temp, null, ct).ConfigureAwait(false);
        try
        {
            if (mode is { } m) await files.ChmodAsync(temp, m, ct).ConfigureAwait(false);
            await files.RenameAsync(temp, path, overwrite: true, ct).ConfigureAwait(false);
        }
        catch
        {
            try { await files.DeleteAsync(new RemoteEntry("", temp, RemoteEntryKind.File, 0, default, 0, 0, 0), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (IsFileError(ex)) { }
            throw;
        }
        return await files.StatAsync(path, ct).ConfigureAwait(false) ?? throw new IOException($"{path} is missing after the save.");
    }

    /// <summary>What file operations may throw (catch filters): SFTP errors, a dropped connection, local I/O.</summary>
    public static bool IsFileError(Exception ex) => SshConnections.IsConnectError(ex); // the SFTP errors are SshExceptions
}
