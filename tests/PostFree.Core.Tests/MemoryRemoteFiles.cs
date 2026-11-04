using PostFree.Core.Ssh;

namespace PostFree.Core.Tests;

/// <summary>An in-memory host for the file explorer and transfer tests (also linked into the Avalonia tests).</summary>
public sealed class MemoryRemoteFiles : IRemoteFiles
{
    readonly Lock _gate = new();
    readonly Dictionary<string, (byte[]? Data, DateTime Modified, int Mode)> _items = new(StringComparer.Ordinal) { ["/"] = (null, DateTime.UtcNow, 0x1ED) };
    DateTime _clock = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public string Home { get; set; } = "/home/me";

    /// <summary>Upload and download chunk size, and a pause per chunk (to see progress, cancel mid-way).</summary>
    public int Chunk { get; set; } = 64 * 1024;
    public TimeSpan ChunkDelay { get; set; }

    /// <summary>The most uploads and downloads that ran at once.</summary>
    public int MaxConcurrent { get; private set; }
    int _running;

    public int Lists { get; private set; }
    public List<string> Renames { get; } = [];

    public bool Disposed { get; private set; }

    public MemoryRemoteFiles Dir(string path)
    {
        lock (_gate)
        {
            for (var p = RemotePath.Normalize(path); p != "/"; p = RemotePath.Parent(p)) _items.TryAdd(p, (null, Tick(), 0x1ED));
        }
        return this;
    }

    public MemoryRemoteFiles File(string path, string text, int mode = 0x1A4) => File(path, System.Text.Encoding.UTF8.GetBytes(text), mode);

    public MemoryRemoteFiles File(string path, byte[] data, int mode = 0x1A4)
    {
        Dir(RemotePath.Parent(path));
        lock (_gate) _items[RemotePath.Normalize(path)] = (data, Tick(), mode);
        return this;
    }

    public string? Text(string path)
    {
        lock (_gate) return _items.TryGetValue(RemotePath.Normalize(path), out var i) && i.Data is { } d ? System.Text.Encoding.UTF8.GetString(d) : null;
    }

    public bool Exists(string path)
    {
        lock (_gate) return _items.ContainsKey(RemotePath.Normalize(path));
    }

    DateTime Tick() => _clock = _clock.AddSeconds(1);

    RemoteEntry EntryOf(string path, (byte[]? Data, DateTime Modified, int Mode) i) =>
        new(RemotePath.Name(path), path, i.Data is null ? RemoteEntryKind.Directory : RemoteEntryKind.File, i.Data?.Length ?? 4096, i.Modified, i.Mode, 1000, 1000);

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string dir, CancellationToken ct = default)
    {
        dir = RemotePath.Normalize(dir);
        lock (_gate)
        {
            Lists++;
            if (!_items.TryGetValue(dir, out var d) || d.Data is not null) throw new IOException($"No such folder: {dir}");
            return Task.FromResult<IReadOnlyList<RemoteEntry>>([.. _items.Where(kv => kv.Key != "/" && kv.Key != dir && RemotePath.Parent(kv.Key) == dir).Select(kv => EntryOf(kv.Key, kv.Value))]);
        }
    }

    public Task<RemoteEntry?> StatAsync(string path, CancellationToken ct = default)
    {
        path = RemotePath.Normalize(path);
        lock (_gate) return Task.FromResult(_items.TryGetValue(path, out var i) ? EntryOf(path, i) : null);
    }

    public Task CreateDirectoryAsync(string path, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_items.TryAdd(RemotePath.Normalize(path), (null, Tick(), 0x1ED))) throw new IOException("exists");
        }
        return Task.CompletedTask;
    }

    public Task CreateFileAsync(string path, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_items.TryAdd(RemotePath.Normalize(path), ([], Tick(), 0x1A4))) throw new IOException("exists");
        }
        return Task.CompletedTask;
    }

    public Task RenameAsync(string from, string to, bool overwrite, CancellationToken ct = default)
    {
        (from, to) = (RemotePath.Normalize(from), RemotePath.Normalize(to));
        lock (_gate)
        {
            if (!overwrite && _items.ContainsKey(to)) throw new IOException("exists");
            foreach (var key in _items.Keys.Where(k => k == from || k.StartsWith(from + "/", StringComparison.Ordinal)).ToList())
            {
                var item = _items[key];
                _items.Remove(key);
                _items[to + key[from.Length..]] = item;
            }
            Renames.Add($"{from} -> {to}");
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(RemoteEntry entry, CancellationToken ct = default)
    {
        lock (_gate)
            foreach (var key in _items.Keys.Where(k => k == entry.Path || k.StartsWith(entry.Path + "/", StringComparison.Ordinal)).ToList()) _items.Remove(key);
        return Task.CompletedTask;
    }

    public Task ChmodAsync(string path, int mode, CancellationToken ct = default)
    {
        path = RemotePath.Normalize(path);
        lock (_gate) _items[path] = _items[path] with { Mode = mode };
        return Task.CompletedTask;
    }

    public async Task UploadAsync(Stream source, string path, Action<long>? progress, CancellationToken ct = default)
    {
        Enter();
        try
        {
            using var copy = new MemoryStream();
            var buffer = new byte[Chunk];
            int n;
            while ((n = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (ChunkDelay > TimeSpan.Zero) await Task.Delay(ChunkDelay, ct);
                ct.ThrowIfCancellationRequested();
                copy.Write(buffer, 0, n);
                progress?.Invoke(copy.Length);
            }
            File(path, copy.ToArray(), Exists(path) ? (await StatAsync(path, ct))!.Mode : 0x1A4);
        }
        finally { Leave(); }
    }

    public async Task DownloadAsync(string path, Stream target, Action<long>? progress, CancellationToken ct = default)
    {
        Enter();
        try
        {
            byte[] data;
            lock (_gate) data = (_items.TryGetValue(RemotePath.Normalize(path), out var item) ? item.Data : throw new IOException($"No such file: {path}")) ?? throw new IOException("a folder");
            for (var at = 0; at < data.Length; at += Chunk)
            {
                if (ChunkDelay > TimeSpan.Zero) await Task.Delay(ChunkDelay, ct);
                ct.ThrowIfCancellationRequested();
                await target.WriteAsync(data.AsMemory(at, Math.Min(Chunk, data.Length - at)), ct);
                progress?.Invoke(Math.Min(data.Length, at + Chunk));
            }
        }
        finally { Leave(); }
    }

    void Enter()
    {
        lock (_gate) MaxConcurrent = Math.Max(MaxConcurrent, ++_running);
    }

    void Leave()
    {
        lock (_gate) _running--;
    }

    public void Dispose() => Disposed = true;
}
