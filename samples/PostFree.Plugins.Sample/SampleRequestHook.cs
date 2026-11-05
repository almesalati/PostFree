using PostFree.Plugins;

namespace PostFree.Plugins.Sample;

/// <summary>Adds a header to the HTTP and GraphQL requests sent from a request tab. It changes that one send: the saved request stays as it is,
/// and the console names this plugin and what it changed. Hooks see secrets, so never log what they are given.</summary>
public sealed class SampleRequestHook : IRequestHook
{
    public Task<PluginRequest?> BeforeSendAsync(PluginRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<PluginRequest?>(request with { Headers = [.. request.Headers, new("X-PostFree-Sample", "1")] });

    public Task AfterResponseAsync(PluginRequest request, PluginResponse response, CancellationToken cancellationToken) => Task.CompletedTask;
}
