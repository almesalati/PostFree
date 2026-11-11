using PostFree.Core.Http;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>Command snippets: the pinned hosts/snippets/ format, variable resolution and prompts, and broadcasting to many hosts.</summary>
public sealed class SnippetsTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-snippets-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Snippet_files_are_pinned_lf_and_round_trip()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var snippet = new HostSnippet
        {
            Id = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001"), Name = "Disk usage", Command = "df -h {{mount}}",
            Description = "Free space", Labels = ["ops"],
        };
        store.Save(snippet);
        Assert.Equal(Path.Combine(store.HostsPath, "snippets", "Disk usage.snippet.json"), snippet.Path);
        Assert.Equal("""
            {
              "id": "bbbbbbbb-0000-0000-0000-000000000001",
              "name": "Disk usage",
              "command": "df -h {{mount}}",
              "description": "Free space",
              "labels": [
                "ops"
              ]
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(snippet.Path));

        // A host folder beside it is untouched: snippets/ has no group.json, so it is no host folder.
        store.Save(new HostModel { Name = "web1", Address = "10.0.0.5" }, store.HostsPath);
        var tree = store.LoadHosts();
        Assert.Empty(tree.AllGroups());
        Assert.Single(tree.AllHosts());
        var loaded = Assert.Single(tree.Snippets);
        Assert.Equal((snippet.Id, "df -h {{mount}}", snippet.Path), (loaded.Id, loaded.Command, loaded.Path));

        snippet.Name = "Disk";
        store.Save(snippet);
        Assert.False(File.Exists(Path.Combine(store.SnippetsPath, "Disk usage.snippet.json")));
        store.DeleteHostItem(snippet.Path);
        Assert.Empty(store.LoadHosts().Snippets);
    }

    [Fact]
    public void Snippets_file_into_folders_that_nest_move_and_go_when_empty()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var vacuum = new HostSnippet { Name = "Vacuum", Command = "vacuumdb -a", Folder = @" db\backups/ " };
        store.Save(vacuum);
        store.Save(new HostSnippet { Name = "Uptime", Command = "uptime" });
        store.Save(new HostSnippet { Name = "Size", Command = "du -sh", Folder = "db" });

        Assert.Equal(Path.Combine(store.SnippetsPath, "db", "backups", "Vacuum.snippet.json"), vacuum.Path);
        Assert.Equal("db/backups", vacuum.Folder);
        Assert.DoesNotContain("backups", File.ReadAllText(vacuum.Path)); // the folder is the file's place, not a field
        var tree = store.LoadHosts();
        Assert.Empty(tree.AllGroups()); // snippet folders are no host folders
        Assert.Equal(["Uptime", "db / Size", "db / backups / Vacuum"], tree.Snippets.Select(s => s.Display));

        // Moving the last snippet out of a folder removes the folder; so does deleting it.
        var moved = tree.Snippets.Single(s => s.Name == "Vacuum");
        moved.Folder = "";
        store.Save(moved);
        Assert.False(Directory.Exists(Path.Combine(store.SnippetsPath, "db", "backups")));
        store.DeleteSnippet(store.LoadHosts().Snippets.Single(s => s.Name == "Size").Path);
        Assert.False(Directory.Exists(Path.Combine(store.SnippetsPath, "db")));
        Assert.True(Directory.Exists(store.SnippetsPath));

        Assert.Null(HostSnippet.CleanFolder("../outside"));
        Assert.Null(HostSnippet.CleanFolder("db/.hidden"));
        Assert.Throws<ArgumentException>(() => store.Save(new HostSnippet { Name = "x", Command = "x", Folder = ".." }));
    }

    [Fact]
    public void Variables_come_from_the_environment_then_prompts()
    {
        var vars = new VariableContext();
        vars.Environment["service"] = "nginx";
        const string command = "systemctl restart {{service}} && tail -n {{lines}} {{$prompt \"Log file\"}} {{$guid}}";
        var questions = SnippetVariables.Questions(command, vars);
        Assert.Equal(["Log file", "lines"], questions.Select(q => q.Label));

        SnippetVariables.Apply(vars, new Dictionary<string, string> { ["Log file"] = "/var/log/syslog", ["lines"] = "50" });
        Assert.Empty(SnippetVariables.Questions(command, vars));
        Assert.Matches(@"^systemctl restart nginx && tail -n 50 /var/log/syslog [0-9a-f-]{36}$", vars.Resolve(command));
    }

    [Fact]
    public async Task Broadcast_runs_a_few_at_a_time_and_reports_each_host()
    {
        var running = 0;
        var peak = 0;
        var started = new List<string>();
        var results = new Dictionary<string, BroadcastOutcome>();
        string[] hosts = ["a", "b", "c", "d", "e", "f"];
        await Broadcast.RunAsync(hosts, 2, async (h, ct) =>
        {
            var now = Interlocked.Increment(ref running);
            lock (results) peak = Math.Max(peak, now);
            await Task.Delay(30, ct);
            Interlocked.Decrement(ref running);
            return h switch
            {
                "c" => new SshExecResult(1, "", "boom"),
                "d" => throw new Renci.SshNet.Common.SshAuthenticationException("denied"),
                _ => new SshExecResult(0, $"hi from {h}\n", ""),
            };
        }, h => { lock (started) started.Add(h); }, (h, o) => { lock (results) results[h] = o; }, TestContext.Current.CancellationToken);

        Assert.Equal(2, peak);
        Assert.Equal(6, started.Count);
        Assert.Equal(BroadcastState.Succeeded, results["a"].State);
        Assert.Equal("hi from a\n", results["a"].Output);
        Assert.Equal((BroadcastState.Failed, (int?)1, "boom"), (results["c"].State, results["c"].ExitCode, results["c"].Error));
        Assert.Equal(BroadcastState.Error, results["d"].State);
        Assert.StartsWith("Sign-in refused", results["d"].Error);
        Assert.True(results["a"].Duration >= TimeSpan.FromMilliseconds(20));
    }

    [Fact]
    public async Task Cancelling_a_broadcast_stops_the_running_and_skips_the_rest()
    {
        using var cts = new CancellationTokenSource();
        var results = new Dictionary<string, BroadcastOutcome>();
        var started = 0;
        var run = Broadcast.RunAsync(["a", "b", "c", "d"], 1, async (h, ct) =>
        {
            Interlocked.Increment(ref started);
            await Task.Delay(Timeout.Infinite, ct);
            return new SshExecResult(0, "", "");
        }, _ => { }, (h, o) => { lock (results) results[h] = o; }, cts.Token);
        while (Volatile.Read(ref started) == 0) await Task.Delay(5, TestContext.Current.CancellationToken);
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, started);
        Assert.Equal(4, results.Count);
        Assert.All(results.Values, o => Assert.Equal(BroadcastState.Cancelled, o.State));
    }
}
