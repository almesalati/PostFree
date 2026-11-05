using PostFree.Plugins;

namespace PostFreePluginTemplate;

/// <summary>The entry point named by <c>entryType</c> in plugin.json. The app creates it the first time a contribution is used.
/// Everything declared in plugin.json gets its handler here, by the id it has there.</summary>
public sealed class MainPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        // Runs off the UI thread. IPluginHost can be called from any thread.
        context.RegisterCommand("say-hello", _ =>
        {
            context.Host.ShowNotice($"Hello from {context.Plugin.Name}", PluginNoticeKind.Success);
            return Task.CompletedTask;
        });

        // Runs on the UI thread, must be quick, and must return an Avalonia Control.
        context.RegisterPane("pane", () => new MainPane(context));
        return Task.CompletedTask;
    }
}
