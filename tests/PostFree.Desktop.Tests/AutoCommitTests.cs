using PostFree.Core.Git;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

public sealed class AutoCommitTests
{
    [Fact]
    public Task PendingChange_IsCommittedOnClose_BeforeTheDebounce() => Sta.Run(async () =>
    {
        using var temp = new TempWorkspace();
        var ws = temp.Open();
        await ws.AttachGitAsync(new ServerSession(new AppSettings { GitName = "t", GitEmail = "t@localhost" }));
        ws.NewCollection(); // queues "Add collection" behind the ~2 s debounce

        await ws.CloseAsync();

        Assert.Equal("Add collection", new GitSync(temp.Root).History(max: 1).Single().Message);
    });
}
