using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>Replacing a file something else has open for a moment, as a virus scanner or git does just after a write.</summary>
public sealed class WriteAtomicTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("pf-atomic-").FullName;

    string File1 => Path.Combine(_dir, "a.json");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void A_briefly_held_file_is_replaced_once_it_is_free()
    {
        File.WriteAllText(File1, "old");
        var held = new FileStream(File1, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var release = new Timer(_ => held.Dispose(), null, 100, Timeout.Infinite);

        Assert.True(WorkspaceStore.WriteAtomic(File1, "new"u8.ToArray()));

        Assert.Equal("new", File.ReadAllText(File1));
        Assert.False(File.Exists(File1 + ".tmp"));
    }

    [Fact]
    public void A_file_that_stays_held_fails_and_leaves_nothing_behind()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Only Windows refuses to replace an open file.");
        File.WriteAllText(File1, "old");
        using var held = new FileStream(File1, FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.Throws<UnauthorizedAccessException>(() => WorkspaceStore.WriteAtomic(File1, "new"u8.ToArray()));

        Assert.False(File.Exists(File1 + ".tmp"));
    }
}
