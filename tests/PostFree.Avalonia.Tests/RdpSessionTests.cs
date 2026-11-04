using PostFree.Core.Rdp;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Windows only: the real Remote Desktop ActiveX control in its ATL host on its session thread: it is created, starts connecting,
/// reports why a connection to a closed port failed through its event sink, connects again, and disposes without crashing.
/// </summary>
public sealed class RdpSessionTests
{
    [Theory]
    [InlineData("srv", "srv", 3389)]
    [InlineData("srv:3390", "srv", 3390)]
    [InlineData("[fe80::1]:3390", "fe80::1", 3390)]
    [InlineData("[fe80::1]", "fe80::1", 3389)]
    [InlineData("fe80::1", "fe80::1", 3389)]
    public void Quick_connect_reads_the_port_from_the_host(string text, string host, int port) =>
        Assert.Equal((host, port), ViewModels.MainViewModel.SplitHost(text));

    [Fact, System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Control_connects_reports_the_failure_and_disposes()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The embedded Remote Desktop client is Windows only.");
        var failed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = await RdpActiveX.CreateAsync(null, why => failed.TrySetResult(why), null);
        try
        {
            session.Resize(1024, 768, 1.0);
            // Nothing listens on port 1: refused, no network needed.
            var target = new RdpSettings { Host = "127.0.0.1", Port = 1, User = "nobody" };
            session.Connect(target, "not-a-password");
            Assert.Equal(2, await session.StateAsync()); // connecting

            var why = await failed.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            Assert.False(string.IsNullOrWhiteSpace(why));
            Assert.Contains("(code ", why, StringComparison.Ordinal);

            session.Connect(target, null); // the same control connects again
            Assert.Equal(2, await session.StateAsync());
        }
        finally { session.Dispose(); }
    }
}
