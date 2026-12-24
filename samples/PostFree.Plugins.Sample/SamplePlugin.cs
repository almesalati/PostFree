using System.Text.Json;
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

        // The right-click entry gets the request's id, name, method and URL, never its headers, body or secrets.
        // Sending it goes through the app and needs "requests" in the manifest's permissions.
        context.RegisterRequestMenuItem("show-request", async (request, ct) =>
        {
            var run = await context.Host.Workspace.SendSavedAsync(request.Id, ct).ConfigureAwait(false);
            var failed = run.Tests.Count(t => !t.Passed);
            context.Host.ShowNotice(run.Error ?? $"{request.Name}: {run.Response!.StatusCode}, {failed} of {run.Tests.Count} tests failed",
                run.Error is null && failed == 0 ? PluginNoticeKind.Success : PluginNoticeKind.Warning);
        });

        // MCP clients call this while the app's MCP server is on. What it returns is what the client reads.
        context.RegisterMcpTool("find-insecure", async (arguments, ct) =>
        {
            var collection = arguments.TryGetProperty("collection", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            var requests = await context.Host.Workspace.ListRequestsAsync(ct).ConfigureAwait(false);
            var insecure = requests.Where(r => r.Request.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && (collection is null || r.Folders[0] == collection));
            return string.Join('\n', insecure.Select(r => $"{r.Request.Id}  {string.Join('/', r.Folders)}/{r.Request.Name}  {r.Request.Url}"));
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
