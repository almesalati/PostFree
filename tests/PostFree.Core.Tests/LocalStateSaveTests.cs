using PostFree.Core.Http;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>Local state saves on the pool while values keep changing, and nothing asked to be saved is lost.</summary>
public sealed class LocalStateSaveTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-state-" + Guid.NewGuid().ToString("N"));
    string StatePath => Path.Combine(_root, WorkspaceStore.LocalDir, "state.json");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Changes_during_a_save_end_up_on_disk()
    {
        var state = LocalState.Load(_root);
        var env = Guid.NewGuid();
        var secrets = OperatingSystem.IsWindows(); // elsewhere it needs a keyring, which CI doesn't have
        List<Task> saves = [];
        for (var i = 0; i < 500; i++)
        {
            state.Set(env, "k" + i % 50, i.ToString());
            if (secrets) state.Set(env, "s" + i % 5, "secret " + i, secret: true);
            if (secrets && i % 7 == 0) state.Remove(env, "s" + i % 5);
            state.PromptValues["p" + i % 10] = i.ToString();
            saves.Add(state.SaveAsync());
        }
        await Task.WhenAll(saves);

        var loaded = LocalState.Load(_root);
        Assert.Equal(state.CurrentValues(env).OrderBy(v => v.Key), loaded.CurrentValues(env).OrderBy(v => v.Key));
        Assert.Equal("499", loaded.PromptValues["p9"]);
    }

    [Fact]
    public async Task Flush_retries_a_failed_save_and_writes_nothing_when_all_is_saved()
    {
        var state = LocalState.Load(_root);
        state.Flush();
        Assert.False(File.Exists(StatePath)); // nothing to save: no file

        // A file where the .postfree folder goes: the save fails.
        Directory.CreateDirectory(_root);
        var blocker = Path.Combine(_root, WorkspaceStore.LocalDir);
        File.WriteAllText(blocker, "");
        state.Set(LocalState.GlobalsScope, "a", "1");
        await Assert.ThrowsAnyAsync<IOException>(state.SaveAsync);
        File.Delete(blocker);

        state.Flush();
        Assert.Equal("1", LocalState.Load(_root).CurrentValue(LocalState.GlobalsScope, "a"));
    }
}
