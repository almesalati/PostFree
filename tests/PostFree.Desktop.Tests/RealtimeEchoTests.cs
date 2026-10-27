using System.Net.Http;
using System.Windows.Threading;
using PostFree.Core.Model;
using PostFree.Core.Server;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Echo suppression: a teammate's change applied here must not be sent back as if it were a local edit.</summary>
public sealed class RealtimeEchoTests
{
    [Fact]
    public Task AppliedRemoteChange_IsSuppressedAsEcho() => Sta.Run(async () =>
    {
        using var temp = new TempWorkspace();
        var ws = temp.Open();
        var a = ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == "A");
        var dispatcher = Dispatcher.CurrentDispatcher;
        // Nothing listens on port 9: the session stays offline, which is fine for the incoming path.
        await using var session = new RealtimeSession(ws, new PostFreeClient(new HttpClient { BaseAddress = new Uri("http://127.0.0.1:9/") }),
            new Uri("http://127.0.0.1:9/"), Guid.NewGuid(), action => dispatcher.InvokeAsync(action));
        var path = TempWorkspace.Rel(ws, a.Path);
        var folderPath = TempWorkspace.Rel(ws, a.Parent!.Path);
        a.Url = "https://teammate";
        var json = WorkspaceViewModel.ToJson(a);
        a.Url = "";

        session.ApplyIncomingChange(path, json, "mate");
        await Sta.Idle(50);

        Assert.Equal("https://teammate", ws.FindItem(a.Id) is RequestItem r ? r.Url : null);
        Assert.True(session.IsEcho(path));
        Assert.False(session.IsEcho(folderPath + "/B.req.json"));

        session.ApplyIncomingMove(folderPath, folderPath + "-moved", "mate"); // a folder move covers everything below it
        Assert.True(session.IsEcho(folderPath + "-moved/A.req.json"));
    });
}
