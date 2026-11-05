using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Plugin commands and host actions running now, for the status bar. One that ends within <see cref="ShowAfter"/> never shows. Nothing here runs when nothing is running: no timer and no polling.</summary>
// NOTE: this shows that a run is going, not how far along: the contract has no way to report progress. An IProgress passed to a handler would add it.
public sealed class PluginRunsViewModel : ObservableObject
{
    internal static TimeSpan ShowAfter { get; set; } = TimeSpan.FromMilliseconds(300);

    long _started;

    public PluginRunsViewModel() => Items.CollectionChanged += (_, _) =>
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(Only));
    };

    /// <summary>UI thread only.</summary>
    public ObservableCollection<PluginRun> Items { get; } = [];

    public string Summary => Items.Count == 1 ? Items[0].Title : $"{Items.Count} plugin commands running";

    /// <summary>The run when there is one, so the status bar can offer its Cancel without opening anything.</summary>
    public PluginRun? Only => Items.Count == 1 ? Items[0] : null;

    /// <summary>Any thread.</summary>
    internal PluginRun Begin(string plugin, string command)
    {
        var run = new PluginRun(plugin, command) { Started = Interlocked.Increment(ref _started) };
        _ = ShowLaterAsync(run);
        return run;
    }

    /// <summary>Any thread. Showing and removing are both posted, and a run marked ended is never added, so a late show can't leave one behind.</summary>
    internal void End(PluginRun run)
    {
        run.Ended = true;
        Ui.Post(() => Items.Remove(run));
    }

    async Task ShowLaterAsync(PluginRun run)
    {
        await Task.Delay(ShowAfter).ConfigureAwait(false);
        Ui.Post(() =>
        {
            if (run.Ended) return;
            // In the order they started: each run's delay ends on its own thread, so two started together can get here in either order.
            var at = Items.Count;
            while (at > 0 && Items[at - 1].Started > run.Started) at--;
            Items.Insert(at, run);
        });
    }
}

/// <summary>One running command. Cancelling asks the plugin to stop and ends the host's wait at once; the code itself can't be stopped.</summary>
public sealed partial class PluginRun(string plugin, string command)
{
    // Not disposed: it has no timer or wait handle to free, and a click can arrive after the run has ended.
    readonly CancellationTokenSource _cancel = new();

    public string Title { get; } = $"{plugin}: {command}";
    public string CancelName => "Cancel " + Title;
    internal CancellationToken Token => _cancel.Token;
    internal volatile bool Ended;
    internal long Started { get; init; }

    [RelayCommand] void Cancel() => _cancel.Cancel();
}
