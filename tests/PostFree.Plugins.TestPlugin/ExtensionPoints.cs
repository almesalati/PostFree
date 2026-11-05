using Avalonia.Controls;
using Avalonia.Threading;

namespace PostFree.Plugins.TestPlugin;

/// <summary>Working examples of the read-only app state, a status bar item, a request menu entry and response viewers. Notices say what ran.</summary>
public sealed class ExtensionPointsPlugin : IPlugin
{
    IDisposable? _subscription;

    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.Host.ShowNotice("activated");
        var status = context.RegisterStatusBarItem("status");

        // Set from the pool, as a plugin would from its own work.
        context.RegisterCommand("refresh", async ct =>
        {
            var state = await context.Host.GetAppStateAsync(ct).ConfigureAwait(false);
            status.SetText(state.SelectedRequest?.Name ?? "no request");
            context.Host.ShowNotice("state " + System.Text.Json.JsonSerializer.Serialize(state));
        });
        context.RegisterCommand("reset", _ =>
        {
            status.SetText(null);
            return Task.CompletedTask;
        });
        context.RegisterCommand("flood", _ =>
        {
            for (var i = 0; i <= 100_000; i++) status.SetText("count " + i);
            return Task.CompletedTask;
        });
        context.RegisterCommand("subscribe", _ =>
        {
            _subscription = context.Host.SubscribeAppState((state, _) =>
            {
                context.Host.ShowNotice($"changed {state.WorkspaceName}|{state.EnvironmentName}|{state.SelectedRequest?.Name}|{state.SelectedRequest?.Url}|pool={Thread.CurrentThread.IsThreadPoolThread}");
                return Task.CompletedTask;
            });
            return Task.CompletedTask;
        });
        context.RegisterCommand("unsubscribe", _ =>
        {
            _subscription?.Dispose();
            return Task.CompletedTask;
        });

        context.RegisterRequestMenuItem("inspect", (request, _) =>
        {
            context.Host.ShowNotice($"menu {request.Name}|{request.Method}|{request.Url}|pool={Thread.CurrentThread.IsThreadPoolThread}");
            return Task.CompletedTask;
        });
        context.RegisterRequestMenuItem("boom", (_, _) => throw new InvalidOperationException("menu entry exploded"));

        context.RegisterResponseViewer("summary", response =>
        {
            context.Host.ShowNotice("viewer built");
            return new ByteSummaryView(response);
        });
        context.RegisterResponseViewer("broken", _ => throw new InvalidOperationException("viewer exploded"));
        return Task.CompletedTask;
    }
}

/// <summary>How a viewer treats a body of any size: the view comes back at once, and the body is read off the UI thread.</summary>
sealed class ByteSummaryView : TextBlock
{
    public ByteSummaryView(PluginResponse response)
    {
        Text = "reading the body";
        var body = response.Body;
        _ = Task.Run(() =>
        {
            long sum = 0;
            foreach (var b in body.Span) sum += b;
            Dispatcher.UIThread.Post(() => Text = $"{response.StatusCode}: {body.Length:N0} bytes, sum {sum}");
        });
    }
}

/// <summary>Subscribers that behave and subscribers that don't, each started by a command, for the runtime's tests.</summary>
public sealed class StateModesPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        var status = context.RegisterStatusBarItem("status");
        foreach (var (what, id) in new[] { ("undeclared", "not-declared"), ("duplicate", "status") })
        {
            try { context.RegisterStatusBarItem(id); }
            catch (ArgumentException ex) { context.Logger.Log(PluginLogLevel.Info, $"{what}: {ex.GetType().Name}"); }
        }
        context.RegisterCommand("subscribe", _ =>
        {
            context.Host.SubscribeAppState((state, ct) =>
            {
                context.Logger.Log(PluginLogLevel.Info, "good " + state.WorkspaceName);
                status.SetText(state.WorkspaceName);
                return Task.CompletedTask;
            });
            return Task.CompletedTask;
        });
        context.RegisterCommand("subscribe-bad", _ =>
        {
            context.Host.SubscribeAppState((state, _) => state.WorkspaceName switch
            {
                "throw" => throw new InvalidOperationException("subscriber exploded"),
                "null" => null!,
                "ignore-token" => Task.Delay(Timeout.Infinite),
                _ => Task.CompletedTask,
            });
            return Task.CompletedTask;
        });
        context.RegisterCommand("subscribe-slow", _ =>
        {
            context.Host.SubscribeAppState(async (state, _) =>
            {
                context.Logger.Log(PluginLogLevel.Info, "slow start " + state.WorkspaceName);
                await Task.Delay(400).ConfigureAwait(false);
                context.Logger.Log(PluginLogLevel.Info, "slow end " + state.WorkspaceName);
            });
            return Task.CompletedTask;
        });
        var subscriptions = new List<IDisposable>();
        context.RegisterCommand("subscribe-twice-then-dispose", _ =>
        {
            subscriptions.Add(context.Host.SubscribeAppState((_, _) => Task.CompletedTask));
            subscriptions.Add(context.Host.SubscribeAppState((_, _) => Task.CompletedTask));
            return Task.CompletedTask;
        });
        context.RegisterCommand("dispose-one", _ =>
        {
            subscriptions[^1].Dispose();
            subscriptions.RemoveAt(subscriptions.Count - 1);
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }
}
