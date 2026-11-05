using PostFree.Plugins;

namespace PostFree.Core.Plugins;

/// <summary>Tells subscribed plugins when <see cref="PluginAppState"/> changes. Exists only once a plugin subscribes, and the app watches its view-models only while one is
/// subscribed, so with none this costs nothing. A change only sets a flag on the thread that made it: the state is read and delivered later, off that thread, at most once per
/// <see cref="Coalesce"/>. Each subscriber gets one call at a time through <see cref="PluginRuntime.InvokeAsync{T}"/>, so a slow or throwing one holds up nobody else.</summary>
internal sealed class PluginAppStateFeed(PluginRuntime runtime, IPluginHostBridge host)
{
    internal static readonly TimeSpan Coalesce = TimeSpan.FromMilliseconds(100), HandlerBudget = TimeSpan.FromSeconds(2), ReadBudget = TimeSpan.FromSeconds(10);

    readonly Lock _gate = new();
    readonly List<Subscriber> _subscribers = [];
    IDisposable? _watch;
    int _pending;

    public IDisposable Subscribe(string pluginId, Func<PluginAppState, CancellationToken, Task> handler)
    {
        var subscriber = new Subscriber(this, pluginId, handler);
        lock (_gate)
        {
            _subscribers.Add(subscriber);
            _watch ??= host.WatchAppState(Signal);
        }
        return subscriber;
    }

    void Unsubscribe(Subscriber subscriber)
    {
        IDisposable? watch = null;
        lock (_gate)
        {
            if (_subscribers.Remove(subscriber) && _subscribers.Count == 0) (watch, _watch) = (_watch, null);
        }
        watch?.Dispose();
    }

    void Signal()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 0) _ = Task.Run(PumpAsync);
    }

    async Task PumpAsync()
    {
        await Task.Delay(Coalesce).ConfigureAwait(false);
        Volatile.Write(ref _pending, 0); // a change from here on starts another pump
        Subscriber[] subscribers;
        lock (_gate) subscribers = [.. _subscribers];
        if (subscribers.Length == 0) return;
        PluginAppState state;
        try
        {
            using var timeout = new CancellationTokenSource(ReadBudget);
            state = await host.GetAppStateAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            return; // the UI thread is held, or the app is closing: the next change reads again
        }
        foreach (var subscriber in subscribers) Deliver(subscriber, state);
    }

    void Deliver(Subscriber s, PluginAppState state)
    {
        if (Equals(Volatile.Read(ref s.Last), state)) return;
        if (Interlocked.CompareExchange(ref s.Busy, 1, 0) != 0)
        {
            Volatile.Write(ref s.Missed, true);
            if (Volatile.Read(ref s.Busy) == 0) Signal(); // it finished just before that write and did not see it
            return;
        }
        Volatile.Write(ref s.Last, state);
        // NOTE: a handler that never returns gets no more calls for the rest of the run, which keeps it from taking a pool thread per change. It isn't told; a timeout is logged once. A way to drop the subscription and say so in the Extensions window would make it visible.
        _ = runtime.InvokeAsync(s.PluginId, "App state handler", HandlerBudget, async ct =>
        {
            try
            {
                await s.Handler(state, ct).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref s.Busy, 0);
                if (Interlocked.Exchange(ref s.Missed, false)) Signal();
            }
        });
    }

    sealed class Subscriber(PluginAppStateFeed feed, string pluginId, Func<PluginAppState, CancellationToken, Task> handler) : IDisposable
    {
        public string PluginId => pluginId;
        public Func<PluginAppState, CancellationToken, Task> Handler => handler;
        public PluginAppState? Last;
        public int Busy;
        public bool Missed;

        public void Dispose() => feed.Unsubscribe(this);
    }
}
