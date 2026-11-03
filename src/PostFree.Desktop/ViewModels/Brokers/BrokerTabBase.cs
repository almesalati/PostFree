using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;

namespace PostFree.Desktop.ViewModels;

/// <summary>A refresh interval choice: seconds (0: paused).</summary>
public sealed record BrokerInterval(int Seconds, string Label)
{
    public override string ToString() => Label;

    public static IReadOnlyList<BrokerInterval> All { get; } =
        [new(1, "Every second"), new(2, "Every 2 s"), new(5, "Every 5 s"), new(10, "Every 10 s"), new(30, "Every 30 s"), new(60, "Every minute"), new(0, "Paused")];
}

/// <summary>
/// Base of the broker tabs (the broker itself, a queue / exchange / connection / channel / node): the broker by id (it may load
/// after a restored tab), its management API client (rebuilt when the target changes: another environment, an edit), and the
/// live refresh. Polling runs only while the tab shows (<see cref="Start"/> / <see cref="Stop"/> from the view), skips while the
/// window is minimized, and backs off (doubling, up to a minute) while the broker doesn't answer.
/// </summary>
public abstract partial class BrokerTabBase : TabViewModel
{
    const int MaxBackoffSeconds = 60;
    IDisposable? _timer;
    DateTime _due;
    int _failures;
    RabbitApi? _api;

    protected BrokerTabBase(WorkspaceViewModel owner, BrokerModel? broker, int seconds) : base(owner)
    {
        Broker = broker;
        Interval = BrokerInterval.All.FirstOrDefault(i => i.Seconds == seconds) ?? BrokerInterval.All[2];
        Brokers.ListChanged += OnListChanged;
    }

    public BrokersViewModel Brokers => Owner.Brokers;
    [ObservableProperty] public partial BrokerModel? Broker { get; set; }

    /// <summary>A restored tab's broker id until the brokers are read (they load after the session).</summary>
    public Guid? PendingBrokerId { get; init; }

    /// <summary>A Fluent icon name for the tab header.</summary>
    public abstract string Icon { get; }

    /// <summary>Background polling; user actions use their own runs, so a refresh never cancels them.</summary>
    public NetworkJob Job { get; } = new();
    public IReadOnlyList<BrokerInterval> Intervals => BrokerInterval.All;
    [ObservableProperty] public partial BrokerInterval Interval { get; set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial bool IsUnreachable { get; private set; }
    [ObservableProperty] public partial bool IsActing { get; private set; }

    partial void OnIntervalChanged(BrokerInterval value) => _due = DateTime.UtcNow; // the next tick refreshes and starts the new pace

    void OnListChanged()
    {
        if (Broker is null && PendingBrokerId is { } pending && Brokers.List.Find(pending) is { } found)
        {
            Broker = found;
            OnBrokerRestored();
            return;
        }
        if (Broker is not { } b) return;
        var now = Brokers.List.Find(b.Id);
        if (!ReferenceEquals(now, b)) Broker = now;
    }

    /// <summary>A restored tab found its broker: set the title, refresh.</summary>
    protected virtual void OnBrokerRestored() => _due = DateTime.UtcNow;

    /// <summary>The API client for the broker as it is reached now (UI thread; a new one when the target changed).</summary>
    /// <exception cref="InvalidOperationException">No broker (deleted), or its URL isn't one.</exception>
    protected RabbitApi Api()
    {
        if (Broker is not { } b) throw new InvalidOperationException("This broker is no longer in the workspace.");
        BrokerTarget target;
        try { target = Brokers.Target(b); }
        catch (ArgumentException ex) { throw new InvalidOperationException(ex.Message, ex); }
        if (_api?.Target != target)
        {
            _api?.Dispose();
            _api = new RabbitApi(target);
        }
        return _api;
    }

    /// <summary>Reads what the tab shows now (the visible page only).</summary>
    protected abstract Task RefreshAsync(RabbitApi api, CancellationToken ct);

    // ---- Live refresh ----

    /// <summary>The tab shows: refresh now, then at <see cref="Interval"/>.</summary>
    public void Start()
    {
        if (_timer is not null) return;
        _timer = Ui.StartTimer(TimeSpan.FromMilliseconds(250), Tick);
        _due = DateTime.UtcNow;
        Tick();
    }

    /// <summary>The tab is hidden or closed: no more polling.</summary>
    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        Job.Cancel();
    }

    public bool IsLive => _timer is not null;

    void Tick()
    {
        if (Job.IsBusy || DateTime.UtcNow < _due || Ui.IsMinimized || Broker is null || Interval.Seconds == 0 && _readOnce) return;
        _ = Poll();
    }

    bool _readOnce;

    /// <summary>Refreshes now (the Refresh button, a filter or page change, after an action).</summary>
    [RelayCommand]
    public Task Refresh() => Poll();

    async Task Poll()
    {
        _due = DateTime.MaxValue; // until this one ends
        var t0 = Perf.Now;
        await Job.RunAsync(async ct =>
        {
            if (Broker is null) return;
            await RefreshAsync(Api(), ct);
        });
        var failed = Job.Error is not null;
        _failures = failed ? _failures + 1 : 0;
        var seconds = Math.Max(1, Interval.Seconds);
        var wait = failed ? Math.Min(MaxBackoffSeconds, seconds << Math.Min(_failures, 6)) : seconds;
        _due = DateTime.UtcNow.AddSeconds(wait);
        _readOnce = true;
        IsUnreachable = failed;
        Status = failed ? $"Retrying in {wait} s" : Interval.Seconds == 0 ? "Paused" : $"Updated {DateTime.Now:HH:mm:ss}";
        Perf.Log($"broker refresh: {Title}", t0);
    }

    /// <summary>
    /// A user action (purge, delete, add…): runs <paramref name="work"/> with the API client (its calls run on the pool), says why it
    /// failed, then refreshes. True when it succeeded.
    /// </summary>
    protected async Task<bool> ActAsync(string what, Func<RabbitApi, CancellationToken, Task> work)
    {
        IsActing = true;
        try
        {
            await work(Api(), CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is RabbitApiException or HttpRequestException or InvalidOperationException or FormatException or TaskCanceledException
            or System.Text.Json.JsonException or ArgumentException or IOException or RabbitMQ.Client.Exceptions.BrokerUnreachableException
            or RabbitMQ.Client.Exceptions.OperationInterruptedException)
        {
            _ = Ui.AlertAsync(what, ex.Message);
            return false;
        }
        finally
        {
            IsActing = false;
            _ = Poll();
        }
    }

    /// <summary>Shows a form; true when the user pressed its primary button.</summary>
    protected static async Task<bool> AskAsync(BrokerFormViewModel form) => await Ui.ShowDialogAsync(form) == true;

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();

    public override void OnClosed()
    {
        Stop();
        Brokers.ListChanged -= OnListChanged;
        _api?.Dispose();
        _api = null;
        base.OnClosed();
    }
}
