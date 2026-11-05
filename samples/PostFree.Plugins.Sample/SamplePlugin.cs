using Avalonia.Controls;
using PostFree.Plugins;

namespace PostFree.Plugins.Sample;

/// <summary>The entry point named by <c>entryType</c> in plugin.json. The app creates it the first time a contribution is used.
/// Every contribution declared in plugin.json gets its handler here, by the id it has there.</summary>
public sealed class SamplePlugin : IPlugin
{
    public async Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        // Activation runs off the UI thread, inside a time budget, so a small file read is fine here. Leave slow work for first use.
        var settings = await SampleSettings.LoadAsync(context.DataFolder, cancellationToken).ConfigureAwait(false);

        // Command and host action handlers run off the UI thread. IPluginHost can be called from any thread.
        context.RegisterCommand("say-hello", _ =>
        {
            context.Host.ShowNotice(settings.Greeting, PluginNoticeKind.Success);
            return Task.CompletedTask;
        });
        context.RegisterHostAction("greet-host", (host, _) =>
        {
            context.Host.ShowNotice($"{settings.Greeting}, {host.Name} ({host.Address})");
            return Task.CompletedTask;
        });

        // View factories run on the UI thread, must be quick, and must return an Avalonia Control.
        context.RegisterPane("pane", () => new SamplePane(context, settings));
        context.RegisterOptionsPage("options", () => new SampleOptions { DataContext = settings });
        context.RegisterDocument("tab", request => new TextBlock { Margin = new(16), Text = request.Argument ?? "Opened from the Tools menu." });

        context.RegisterRequestHook("add-header", new SampleRequestHook());
        context.RegisterImporter("request-list", new SampleImporter());

        // The right-click entry gets the request's name, method and URL, never its headers, body or secrets.
        context.RegisterRequestMenuItem("show-request", (request, _) =>
        {
            context.Host.ShowNotice($"{request.Name}: {request.Method} {request.Url}");
            return Task.CompletedTask;
        });

        // Only shown for matching responses, and created only when the user picks it.
        context.RegisterResponseViewer("size", response => new TextBlock { Margin = new(16), Text = $"{response.StatusCode}, {response.Body.Length:N0} bytes" });

        // The item shows its manifest title until activation, then what the plugin sets. The subscription lasts for the run, so it isn't disposed.
        var status = context.RegisterStatusBarItem("environment");
        _ = context.Host.SubscribeAppState((state, _) =>
        {
            status.SetText(state.EnvironmentName ?? "No environment");
            return Task.CompletedTask;
        });
    }
}
