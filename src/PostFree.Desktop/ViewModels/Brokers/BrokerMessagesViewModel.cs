using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A list of messages: "Get messages" results, or a live AMQP session (exchange or stream tail, the firehose) whose messages arrive
/// on the client's threads and are added on the UI thread in batches (one dispatcher step per 50 ms however fast they come). Keeps
/// the newest <see cref="Capacity"/>.
/// </summary>
public sealed partial class BrokerMessagesViewModel : ObservableObject
{
    // NOTE: the newest 1,000 messages are kept and not saved; a busy firehose scrolls older ones away. Writing them to a file
    // (JSON lines) as they arrive is the upgrade for long captures.
    public const int Capacity = 1000;
    RabbitAmqp? _session;
    CancellationTokenSource? _cts;

    public ObservableCollection<BrokerMessage> Messages { get; } = [];
    [ObservableProperty] public partial BrokerMessage? Selected { get; set; }
    [ObservableProperty] public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial bool IsStarting { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial long Received { get; private set; }

    /// <summary>Shows <paramref name="messages"/> in place of what is listed ("Get messages").</summary>
    public void Show(IReadOnlyList<BrokerMessage> messages)
    {
        Messages.Clear();
        foreach (var m in messages) Messages.Add(m);
        Selected = Messages.FirstOrDefault();
        Status = messages.Count == 0 ? "The queue is empty." : $"{messages.Count} message{(messages.Count == 1 ? "" : "s")}";
    }

    /// <summary>Starts a live session: <paramref name="open"/> opens it on the pool with the callback it must call per message.</summary>
    public async Task StartAsync(Func<Action<BrokerMessage>, CancellationToken, Task<RabbitAmqp>> open, string what)
    {
        await StopAsync();
        var cts = _cts = new CancellationTokenSource();
        var batch = new UiBatch<BrokerMessage>(Add, cts.Token);
        (IsStarting, Error, Received) = (true, null, 0);
        Messages.Clear();
        try
        {
            _session = await Task.Run(() => open(m => ((IProgress<BrokerMessage>)batch).Report(m), cts.Token), cts.Token);
            IsRunning = true;
            Status = $"Listening: {what}";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!cts.IsCancellationRequested) Error = ex.Message;
            Status = "";
        }
        finally { IsStarting = false; }
    }

    void Add(List<BrokerMessage> batch)
    {
        foreach (var m in batch) Messages.Add(m);
        var over = Messages.Count - Capacity;
        for (var i = 0; i < over; i++) Messages.RemoveAt(0);
        Received += batch.Count;
        Selected ??= Messages.FirstOrDefault();
    }

    /// <summary>Ends the live session (on the pool: closing waits for the broker).</summary>
    [RelayCommand]
    public async Task StopAsync()
    {
        _cts?.Cancel();
        _cts = null;
        var session = _session;
        _session = null;
        IsRunning = false;
        if (session is not null)
        {
            await Task.Run(async () => await session.DisposeAsync());
            Status = $"Stopped after {Received:N0} message{(Received == 1 ? "" : "s")}";
        }
    }

    [RelayCommand]
    void Clear()
    {
        Messages.Clear();
        Selected = null;
    }

    [RelayCommand] Task CopyPayload() => Selected is { } m ? Ui.CopyTextAsync(m.Payload) : Task.CompletedTask;
}
