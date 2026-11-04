using PostFree.Core.Ssh;

namespace PostFree.Core.Tests;

/// <summary>The file explorer's logic: remote paths and permissions, the transfer queue (concurrency, progress, cancel, retry,
/// conflicts) and the edit-in-place save (atomic write, the changed-since-open check).</summary>
public sealed class SftpTests : IDisposable
{
    readonly string _local = Directory.CreateTempSubdirectory("pf-sftp-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_local, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Paths_normalize_combine_and_split_into_a_breadcrumb()
    {
        Assert.Equal("/var/log", RemotePath.Normalize("/var//log/./x/../"));
        Assert.Equal("/", RemotePath.Normalize("/.."));
        Assert.Equal("/etc/nginx", RemotePath.Combine("/etc/", "nginx"));
        Assert.Equal("/tmp", RemotePath.Combine("/etc", "/tmp"));
        Assert.Equal("/etc", RemotePath.Parent("/etc/nginx"));
        Assert.Equal("/", RemotePath.Parent("/etc"));
        Assert.Equal("nginx.conf", RemotePath.Name("/etc/nginx/nginx.conf"));
        Assert.Equal([("/", "/"), ("etc", "/etc"), ("nginx", "/etc/nginx")], RemotePath.Segments("/etc/nginx/"));
        Assert.Equal([("/", "/")], RemotePath.Segments("/"));
        Assert.Equal("report (2).txt", RemotePath.FreeName("report.txt", n => n is "report.txt" or "report (1).txt"));
        Assert.Equal("Makefile (1)", RemotePath.FreeName("Makefile", n => n == "Makefile"));
        Assert.Equal("'it'\\''s here'", RemotePath.Quote("it's here"));
    }

    [Fact]
    public void Permissions_format_and_parse()
    {
        Assert.Equal("drwxr-xr-x", RemotePermissions.Format(0x1ED, RemoteEntryKind.Directory));
        Assert.Equal("-rw-r-----", RemotePermissions.Format(0x1A0, RemoteEntryKind.File));
        Assert.Equal("-rwsr-xr-x", RemotePermissions.Format(0x9ED, RemoteEntryKind.File));
        Assert.Equal("drwxrwxrwt", RemotePermissions.Format(0x3FF, RemoteEntryKind.Directory));
        Assert.Equal("0755", RemotePermissions.Octal(0x1ED));
        Assert.Equal(0x1ED, RemotePermissions.ParseOctal("755"));
        Assert.Equal(0x1A4, RemotePermissions.ParseOctal("0644"));
        Assert.Null(RemotePermissions.ParseOctal("789"));
        Assert.Null(RemotePermissions.ParseOctal("12345"));
    }

    string LocalFile(string name, int size)
    {
        var path = Path.Combine(_local, name);
        File.WriteAllBytes(path, [.. Enumerable.Range(0, size).Select(i => (byte)i)]);
        return path;
    }

    [Fact]
    public async Task Queue_runs_a_few_at_a_time_and_reports_progress()
    {
        var remote = new MemoryRemoteFiles { Chunk = 1024, ChunkDelay = TimeSpan.FromMilliseconds(5) }.Dir("/up");
        var queue = new TransferQueue(remote, concurrency: 2);
        var jobs = Enumerable.Range(0, 5).Select(i => queue.Upload(LocalFile($"f{i}.bin", 8 * 1024), $"/up/f{i}.bin")).ToList();
        Assert.Equal(5, queue.Pending);
        await queue.WhenIdle().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.All(jobs, j => Assert.Equal(TransferState.Done, j.State));
        Assert.Equal(2, remote.MaxConcurrent);
        Assert.All(jobs, j => Assert.Equal((8 * 1024, 1.0), (j.Transferred, j.Fraction)));
        Assert.True(jobs[0].BytesPerSecond > 0);
        Assert.Equal(8 * 1024, (await remote.StatAsync("/up/f3.bin", TestContext.Current.CancellationToken))!.Size);

        // Download back, and a remote folder as a whole.
        remote.File("/up/sub/deep.txt", "deep");
        var down = queue.Download("/up/f1.bin", Path.Combine(_local, "back.bin"), 8 * 1024);
        var folder = await queue.DownloadFolderAsync((await remote.StatAsync("/up", TestContext.Current.CancellationToken))!, Path.Combine(_local, "copy"), TestContext.Current.CancellationToken);
        await queue.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TransferState.Done, down.State);
        Assert.Equal(File.ReadAllBytes(Path.Combine(_local, "f1.bin")), File.ReadAllBytes(Path.Combine(_local, "back.bin")));
        Assert.Equal(6, folder.Count);
        Assert.Equal("deep", File.ReadAllText(Path.Combine(_local, "copy", "up", "sub", "deep.txt")));
        Assert.Empty(Directory.EnumerateFiles(_local, "*.part", SearchOption.AllDirectories));

        // A local folder up, directories created first.
        Directory.CreateDirectory(Path.Combine(_local, "site", "css"));
        File.WriteAllText(Path.Combine(_local, "site", "css", "a.css"), "body{}");
        var up = await queue.UploadFolderAsync(Path.Combine(_local, "site"), "/up", TestContext.Current.CancellationToken);
        await queue.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);
        Assert.Single(up);
        Assert.Equal("body{}", remote.Text("/up/site/css/a.css"));
        queue.ClearFinished();
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public async Task Cancel_and_retry()
    {
        var remote = new MemoryRemoteFiles { Chunk = 1024, ChunkDelay = TimeSpan.FromMilliseconds(20) }.Dir("/up");
        var queue = new TransferQueue(remote, concurrency: 1);
        var states = new List<TransferState>();
        var job = queue.Upload(LocalFile("big.bin", 64 * 1024), "/up/big.bin");
        queue.StateChanged += j => { lock (states) states.Add(j.State); };
        while (job.Transferred == 0) await Task.Delay(5, TestContext.Current.CancellationToken);
        var queued = queue.Upload(LocalFile("next.bin", 10), "/up/next.bin"); // the one slot is taken: it waits
        queue.Cancel(job);
        queue.Cancel(queued); // still waiting for a slot
        await queue.WhenIdle().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal((TransferState.Cancelled, TransferState.Cancelled), (job.State, queued.State));
        Assert.True(job.CanRetry);
        Assert.False(remote.Exists("/up/big.bin"));

        remote.ChunkDelay = TimeSpan.Zero;
        queue.Retry(job);
        await queue.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TransferState.Done, job.State);
        Assert.Equal(64 * 1024, (await remote.StatAsync("/up/big.bin", TestContext.Current.CancellationToken))!.Size);
        lock (states) Assert.Contains(TransferState.Running, states);

        // A failure keeps its message and can be retried.
        var missing = queue.Download("/up/nope.bin", Path.Combine(_local, "nope.bin"), 1);
        await queue.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TransferState.Failed, missing.State);
        Assert.NotNull(missing.Error);
    }

    [Fact]
    public async Task Conflicts_overwrite_skip_or_rename_and_for_all_holds_until_idle()
    {
        var remote = new MemoryRemoteFiles().File("/up/a.txt", "old").File("/up/b.txt", "old").File("/up/c.txt", "old");
        var queue = new TransferQueue(remote, concurrency: 1);
        var asked = new List<string>();
        var answers = new Queue<ConflictAnswer>([new(ConflictChoice.Skip), new(ConflictChoice.Rename), new(ConflictChoice.Overwrite, ForAll: true)]);
        queue.Conflict = j =>
        {
            lock (asked) asked.Add(j.Name);
            return Task.FromResult(answers.Dequeue());
        };
        File.WriteAllText(Path.Combine(_local, "a.txt"), "new");
        File.WriteAllText(Path.Combine(_local, "b.txt"), "new");
        File.WriteAllText(Path.Combine(_local, "c.txt"), "new");
        File.WriteAllText(Path.Combine(_local, "d.txt"), "new");
        var a = queue.Upload(Path.Combine(_local, "a.txt"), "/up/a.txt");
        await queue.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);
        var b = queue.Upload(Path.Combine(_local, "b.txt"), "/up/b.txt");
        await queue.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);
        var c = queue.Upload(Path.Combine(_local, "c.txt"), "/up/c.txt");
        var c2 = queue.Upload(Path.Combine(_local, "c.txt"), "/up/a.txt"); // one of the two asks; the "for all" overwrite answers the other
        var d = queue.Upload(Path.Combine(_local, "d.txt"), "/up/d.txt"); // no conflict, not asked
        await queue.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, asked.Count);
        Assert.Equal(["a.txt", "b.txt"], asked.Take(2));
        Assert.Equal(TransferState.Skipped, a.State);
        Assert.Equal("old", remote.Text("/up/b.txt"));
        Assert.Equal("/up/b (1).txt", b.RemotePath);
        Assert.Equal("new", remote.Text("/up/b (1).txt"));
        Assert.Equal(("new", "new"), (remote.Text("/up/c.txt"), remote.Text("/up/a.txt")));
        Assert.Equal((TransferState.Done, TransferState.Done), (c.State, c2.State));
        Assert.Equal(TransferState.Done, d.State);

        // Downloads rename locally; the earlier "for all" ended with the idle queue, so this asks again.
        answers.Enqueue(new(ConflictChoice.Rename));
        var down = queue.Download("/up/c.txt", Path.Combine(_local, "c.txt"), 3);
        await queue.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(Path.Combine(_local, "c (1).txt"), down.LocalPath);
        Assert.Equal(4, asked.Count);
    }

    [Fact]
    public async Task Save_in_place_is_atomic_and_detects_a_change_since_open()
    {
        var remote = new MemoryRemoteFiles().File("/etc/app.conf", "a=1\n", mode: 0x1A0);
        var opened = (await remote.StatAsync("/etc/app.conf", TestContext.Current.CancellationToken))!;
        Assert.False(RemoteText.Changed(opened.Stamp, await remote.StatAsync("/etc/app.conf", TestContext.Current.CancellationToken)));

        var saved = await RemoteText.WriteAtomicAsync(remote, "/etc/app.conf", RemoteText.Encode("a=2\n", bom: false), opened.Mode, TestContext.Current.CancellationToken);
        Assert.Equal("a=2\n", remote.Text("/etc/app.conf"));
        Assert.Equal(0x1A0, saved.Mode); // the original's permissions
        Assert.Matches(@"^/etc/\.app\.conf\.pf-[0-9a-f]{8}\.tmp -> /etc/app\.conf$", Assert.Single(remote.Renames));
        Assert.Single(await remote.ListAsync("/etc", TestContext.Current.CancellationToken)); // no temporary file left

        // Someone else wrote it meanwhile: the stamp of the opened version no longer matches.
        remote.File("/etc/app.conf", "a=3\n");
        Assert.True(RemoteText.Changed(saved.Stamp, await remote.StatAsync("/etc/app.conf", TestContext.Current.CancellationToken)));
        Assert.True(RemoteText.Changed(saved.Stamp, null)); // deleted
    }

    [Fact]
    public void Text_detection_and_encoding()
    {
        Assert.True(RemoteText.LooksBinary([0x7F, 0x45, 0x4C, 0x46, 0x00, 0x01]));
        Assert.False(RemoteText.LooksBinary("plain text\n"u8));
        var (text, bom) = RemoteText.Decode([0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i']);
        Assert.Equal(("hi", true), (text, bom));
        Assert.Equal([0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i'], RemoteText.Encode("hi", bom: true));
    }

    /// <summary>
    /// Against a real server: <c>PF_SSH_HOST=host:port PF_SSH_USER=u PF_SSH_PASSWORD=p dotnet test --project tests/PostFree.Core.Tests
    /// --filter-class "*SftpTests" -- --explicit only</c>. Works in a fresh /tmp/pf-&lt;guid&gt; folder (removed after): upload, list,
    /// download, rename, chmod, the atomic save and its changed-since-open check, and a broadcast over the pooled connection.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task Live_sftp_and_broadcast()
    {
        var ct = TestContext.Current.CancellationToken;
        var hostPort = Environment.GetEnvironmentVariable("PF_SSH_HOST") ?? "127.0.0.1:2222";
        var (host, port) = hostPort.Split(':') is [var h, var p] ? (h, int.Parse(p, System.Globalization.CultureInfo.InvariantCulture)) : (hostPort, 22);
        var target = new SshTarget(Guid.NewGuid(), "live", host, port, Environment.GetEnvironmentVariable("PF_SSH_USER") ?? "test",
            SshAuthKind.Password, null, Environment.GetEnvironmentVariable("PF_SSH_PASSWORD") ?? "test", null, null);
        using var connections = new SshConnections(KnownHosts.ForWorkspace(_local)) { ConfirmHostKey = _ => Task.FromResult(true) };
        using var files = await SftpRemoteFiles.OpenAsync(connections, target, ct);
        var dir = $"/tmp/pf-{Guid.NewGuid():N}";
        await files.CreateDirectoryAsync(dir, ct);
        try
        {
            var queue = new TransferQueue(files);
            var up = queue.Upload(LocalFile("data.bin", 300_000), $"{dir}/data.bin");
            await queue.WhenIdle().WaitAsync(ct);
            Assert.Equal(TransferState.Done, up.State);
            var listed = Assert.Single(await files.ListAsync(dir, ct));
            Assert.Equal(("data.bin", 300_000L, RemoteEntryKind.File), (listed.Name, listed.Size, listed.Kind));

            var down = queue.Download($"{dir}/data.bin", Path.Combine(_local, "back.bin"), listed.Size);
            await queue.WhenIdle().WaitAsync(ct);
            Assert.Equal(File.ReadAllBytes(Path.Combine(_local, "data.bin")), File.ReadAllBytes(Path.Combine(_local, "back.bin")));

            await files.RenameAsync($"{dir}/data.bin", $"{dir}/moved.bin", overwrite: false, ct);
            await files.ChmodAsync($"{dir}/moved.bin", 0x1E0, ct); // 0740
            Assert.Equal("-rwxr-----", (await files.StatAsync($"{dir}/moved.bin", ct))!.Permissions);

            // Edit in place: an atomic save keeps the mode; a change made on the server meanwhile is seen.
            await files.CreateFileAsync($"{dir}/app.conf", ct);
            await files.ChmodAsync($"{dir}/app.conf", 0x1A0, ct); // 0640
            var opened = (await files.StatAsync($"{dir}/app.conf", ct))!;
            var saved = await RemoteText.WriteAtomicAsync(files, $"{dir}/app.conf", RemoteText.Encode("port=80\n", false), opened.Mode, ct);
            Assert.Equal((8L, 0x1A0), (saved.Size, saved.Mode));
            Assert.Equal(["app.conf", "moved.bin"], (await files.ListAsync(dir, ct)).Select(e => e.Name).Order()); // no temporary file left
            Assert.False(RemoteText.Changed(saved.Stamp, await files.StatAsync($"{dir}/app.conf", ct)));
            var edit = await connections.RunAsync(target, $"echo 'port=9090' >> {RemotePath.Quote(dir + "/app.conf")}", ct);
            Assert.True(edit.Succeeded, edit.Error);
            Assert.True(RemoteText.Changed(saved.Stamp, await files.StatAsync($"{dir}/app.conf", ct)));

            // Broadcast: two runs at once over the pooled connection, one fails with its exit code.
            Dictionary<string, BroadcastOutcome> results = [];
            await Broadcast.RunAsync(["ok", "fail"], 2, (name, c) => connections.RunAsync(target, name == "ok" ? $"cat {RemotePath.Quote(dir + "/app.conf")}" : "exit 3", c),
                _ => { }, (name, o) => { lock (results) results[name] = o; }, ct);
            Assert.Equal((BroadcastState.Succeeded, "port=80\nport=9090\n"), (results["ok"].State, results["ok"].Output));
            Assert.Equal((BroadcastState.Failed, (int?)3), (results["fail"].State, results["fail"].ExitCode));
        }
        finally
        {
            await files.DeleteAsync(new RemoteEntry("", dir, RemoteEntryKind.Directory, 0, default, 0, 0, 0), CancellationToken.None);
        }
        Assert.Null(await files.StatAsync(dir, ct));
    }
}
