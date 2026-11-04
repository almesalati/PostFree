using System.Diagnostics;

namespace PostFree.Core.Ssh;

public enum TransferDirection { Upload, Download }

public enum TransferState { Queued, Running, Done, Failed, Cancelled, Skipped }

/// <summary>What to do when the target of a transfer exists already.</summary>
public enum ConflictChoice { Overwrite, Skip, Rename }

/// <summary>The answer to a conflict; <paramref name="ForAll"/> answers the rest of the queue's conflicts the same way.</summary>
public sealed record ConflictAnswer(ConflictChoice Choice, bool ForAll = false);

/// <summary>
/// One file going up or down. Progress fields are written by the transfer (a pool thread) and read by the UI on a timer, so they are
/// plain volatile reads, no event per chunk; <see cref="TransferQueue.StateChanged"/> fires when <see cref="State"/> changes.
/// </summary>
public sealed class TransferJob
{
    internal TransferJob(TransferDirection direction, string localPath, string remotePath, long total) =>
        (Direction, LocalPath, RemotePath, Total) = (direction, localPath, remotePath, total);

    public TransferDirection Direction { get; }
    /// <summary>The local file (the source of an upload, the target of a download; a rename on conflict changes it).</summary>
    public string LocalPath { get; internal set; }
    /// <summary>The remote file (the target of an upload, the source of a download).</summary>
    public string RemotePath { get; internal set; }
    public string Name => Direction == TransferDirection.Upload ? Ssh.RemotePath.Name(RemotePath) : Path.GetFileName(LocalPath);

    long _total, _done;
    long _started, _ended;

    public long Total { get => Volatile.Read(ref _total); internal set => Volatile.Write(ref _total, value); }
    public long Transferred { get => Volatile.Read(ref _done); internal set => Volatile.Write(ref _done, value); }
    public TransferState State { get; internal set; }
    public string? Error { get; internal set; }

    /// <summary>0..1 (1 for an empty file once done).</summary>
    public double Fraction => Total > 0 ? Math.Min(1, (double)Transferred / Total) : State == TransferState.Done ? 1 : 0;

    /// <summary>Average bytes per second since it started (to the end, once finished).</summary>
    public double BytesPerSecond
    {
        get
        {
            var started = Volatile.Read(ref _started);
            if (started == 0) return 0;
            var end = Volatile.Read(ref _ended) is var e and > 0 ? e : Stopwatch.GetTimestamp();
            var seconds = Stopwatch.GetElapsedTime(started, end).TotalSeconds;
            return seconds > 0.05 ? Transferred / seconds : 0;
        }
    }

    public bool IsFinished => State is TransferState.Done or TransferState.Failed or TransferState.Cancelled or TransferState.Skipped;
    public bool CanRetry => State is TransferState.Failed or TransferState.Cancelled;

    internal CancellationTokenSource Cancel { get; set; } = new();

    internal void Start()
    {
        Volatile.Write(ref _started, Stopwatch.GetTimestamp());
        Volatile.Write(ref _ended, 0);
        Transferred = 0;
    }

    internal void Stop() => Volatile.Write(ref _ended, Stopwatch.GetTimestamp());
}

/// <summary>
/// Uploads and downloads of one host's file explorer: at most <see cref="Concurrency"/> at a time over <paramref name="files"/>, each
/// cancellable and retryable. A target that exists already goes to <see cref="Conflict"/> (overwrite, skip, or a free name); an
/// answer "for all" holds until the queue is idle. Everything runs on the pool.
/// </summary>
public sealed class TransferQueue(IRemoteFiles files, int concurrency = 3)
{
    readonly SemaphoreSlim _slots = new(concurrency, concurrency);
    readonly SemaphoreSlim _ask = new(1, 1); // one conflict question at a time
    readonly Lock _gate = new();
    readonly List<TransferJob> _jobs = [];
    ConflictAnswer? _forAll;
    int _active;

    public int Concurrency { get; } = concurrency;

    /// <summary>Asked (any thread) when a target exists; null overwrites.</summary>
    public Func<TransferJob, Task<ConflictAnswer>>? Conflict { get; set; }

    /// <summary>A job was queued, started or ended (any thread).</summary>
    public event Action<TransferJob>? StateChanged;

    public IReadOnlyList<TransferJob> Jobs
    {
        get { lock (_gate) return [.. _jobs]; }
    }

    /// <summary>Jobs queued or running.</summary>
    public int Pending
    {
        get { lock (_gate) return _jobs.Count(j => !j.IsFinished); }
    }

    /// <summary>Completes when every job queued so far has ended.</summary>
    public async Task WhenIdle()
    {
        while (true)
        {
            TransferJob[] open;
            lock (_gate) open = [.. _jobs.Where(j => !j.IsFinished)];
            if (open.Length == 0) return;
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    public TransferJob Upload(string localPath, string remotePath) =>
        Add(new TransferJob(TransferDirection.Upload, localPath, remotePath, new FileInfo(localPath).Length));

    public TransferJob Download(string remotePath, string localPath, long size) =>
        Add(new TransferJob(TransferDirection.Download, localPath, remotePath, size));

    /// <summary>
    /// Uploads a local folder into <paramref name="remoteDir"/> (the folder itself, by name): its directories are created now, its files
    /// queued. Returns the jobs.
    /// </summary>
    public async Task<IReadOnlyList<TransferJob>> UploadFolderAsync(string localDir, string remoteDir, CancellationToken ct = default)
    {
        var top = RemotePath.Combine(remoteDir, Path.GetFileName(Path.TrimEndingDirectorySeparator(localDir)));
        List<TransferJob> jobs = [];
        await EnsureDirectoryAsync(top, ct).ConfigureAwait(false);
        foreach (var dir in Directory.EnumerateDirectories(localDir, "*", SearchOption.AllDirectories))
            await EnsureDirectoryAsync(RemotePath.Combine(top, Rel(localDir, dir)), ct).ConfigureAwait(false);
        foreach (var file in Directory.EnumerateFiles(localDir, "*", SearchOption.AllDirectories))
            jobs.Add(Upload(file, RemotePath.Combine(top, Rel(localDir, file))));
        return jobs;
    }

    static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    async Task EnsureDirectoryAsync(string path, CancellationToken ct)
    {
        if (await files.StatAsync(path, ct).ConfigureAwait(false) is not { IsDirectory: true }) await files.CreateDirectoryAsync(path, ct).ConfigureAwait(false);
    }

    /// <summary>Downloads a remote folder into <paramref name="localDir"/> (the folder itself, by name): directories now, files queued.</summary>
    public async Task<IReadOnlyList<TransferJob>> DownloadFolderAsync(RemoteEntry folder, string localDir, CancellationToken ct = default)
    {
        List<TransferJob> jobs = [];
        async Task Walk(string remote, string local)
        {
            Directory.CreateDirectory(local);
            foreach (var e in await files.ListAsync(remote, ct).ConfigureAwait(false))
            {
                if (e.IsDirectory) await Walk(e.Path, Path.Combine(local, e.Name)).ConfigureAwait(false);
                else if (e.Kind == RemoteEntryKind.File) jobs.Add(Download(e.Path, Path.Combine(local, e.Name), e.Size));
            }
        }
        await Walk(folder.Path, Path.Combine(localDir, folder.Name)).ConfigureAwait(false);
        return jobs;
    }

    TransferJob Add(TransferJob job)
    {
        lock (_gate)
        {
            _jobs.Add(job);
            _active++;
        }
        StateChanged?.Invoke(job);
        _ = Task.Run(() => RunAsync(job));
        return job;
    }

    /// <summary>Queues a failed or cancelled job again.</summary>
    public void Retry(TransferJob job)
    {
        lock (_gate)
        {
            if (!job.CanRetry) return;
            (job.State, job.Error, job.Cancel) = (TransferState.Queued, null, new CancellationTokenSource());
            _active++;
        }
        StateChanged?.Invoke(job);
        _ = Task.Run(() => RunAsync(job));
    }

    public void Cancel(TransferJob job) => job.Cancel.Cancel();

    public void CancelAll()
    {
        foreach (var job in Jobs) job.Cancel.Cancel();
    }

    /// <summary>Forgets finished jobs.</summary>
    public void ClearFinished()
    {
        lock (_gate) _jobs.RemoveAll(j => j.IsFinished);
    }

    async Task RunAsync(TransferJob job)
    {
        var ct = job.Cancel.Token;
        try
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!await ResolveConflictAsync(job, ct).ConfigureAwait(false))
                {
                    Set(job, TransferState.Skipped);
                    return;
                }
                job.Start();
                Set(job, TransferState.Running);
                if (job.Direction == TransferDirection.Upload)
                {
                    var source = new FileStream(job.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
                    await using (source.ConfigureAwait(false))
                    {
                        job.Total = source.Length;
                        await files.UploadAsync(source, job.RemotePath, n => job.Transferred = n, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    var partial = job.LocalPath + ".part";
                    try
                    {
                        var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                        await using (target.ConfigureAwait(false))
                            await files.DownloadAsync(job.RemotePath, target, n => job.Transferred = n, ct).ConfigureAwait(false);
                        File.Move(partial, job.LocalPath, overwrite: true);
                    }
                    catch
                    {
                        TryDelete(partial);
                        throw;
                    }
                }
                job.Transferred = Math.Max(job.Transferred, job.Total);
                job.Stop();
                Set(job, TransferState.Done);
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            job.Stop();
            Set(job, TransferState.Cancelled);
        }
        catch (Exception ex) // a background job always ends: whatever failed is shown on its row
        {
            job.Stop();
            job.Error = ex is IOException or UnauthorizedAccessException ? ex.Message : SshConnections.Describe(ex);
            Set(job, TransferState.Failed);
        }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void Set(TransferJob job, TransferState state)
    {
        lock (_gate)
        {
            job.State = state;
            if (job.IsFinished && --_active == 0) _forAll = null; // idle: the next batch asks again
        }
        StateChanged?.Invoke(job);
    }

    /// <summary>False: skip the job. Rename moves its target to a free name.</summary>
    async Task<bool> ResolveConflictAsync(TransferJob job, CancellationToken ct)
    {
        if (!await TargetExistsAsync(job, job.Direction == TransferDirection.Upload ? job.RemotePath : job.LocalPath, ct).ConfigureAwait(false)) return true;
        await _ask.WaitAsync(ct).ConfigureAwait(false);
        ConflictAnswer answer;
        try
        {
            ConflictAnswer? remembered;
            lock (_gate) remembered = _forAll;
            answer = remembered ?? (Conflict is { } ask ? await ask(job).ConfigureAwait(false) : new ConflictAnswer(ConflictChoice.Overwrite));
            if (answer.ForAll) lock (_gate) _forAll = answer;
        }
        finally { _ask.Release(); }
        switch (answer.Choice)
        {
            case ConflictChoice.Skip:
                return false;
            case ConflictChoice.Rename when job.Direction == TransferDirection.Upload:
                var dir = RemotePath.Parent(job.RemotePath);
                var names = (await files.ListAsync(dir, ct).ConfigureAwait(false)).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
                job.RemotePath = RemotePath.Combine(dir, RemotePath.FreeName(RemotePath.Name(job.RemotePath), names.Contains));
                return true;
            case ConflictChoice.Rename:
                var local = Path.GetDirectoryName(job.LocalPath)!;
                job.LocalPath = Path.Combine(local, RemotePath.FreeName(Path.GetFileName(job.LocalPath), n => File.Exists(Path.Combine(local, n)) || Directory.Exists(Path.Combine(local, n))));
                return true;
            default:
                return true;
        }
    }

    async Task<bool> TargetExistsAsync(TransferJob job, string path, CancellationToken ct) =>
        job.Direction == TransferDirection.Upload ? await files.StatAsync(path, ct).ConfigureAwait(false) is not null : File.Exists(path);
}
