using System.Collections.Concurrent;
using PostFree.Core.Plugins;
using PostFree.Plugins;

namespace PostFree.Desktop.ViewModels;

/// <summary>How plugins reach the app. Called from any thread, so everything that touches the UI is posted; a plugin logging in a loop costs a queue, not a dispatcher job per line.</summary>
public sealed class PluginHostBridge : IPluginHostBridge
{
    const int MaxQueuedLines = 2000, LinesPerFlush = 500;

    readonly ConcurrentQueue<ConsoleEntry> _lines = new();
    int _flushing;

    public static PluginHostBridge Instance { get; } = new();

    /// <summary>The shell, once it exists: documents and log lines go to its open workspace.</summary>
    public MainViewModel? Main { get; set; }

    public void ShowNotice(PluginIdentity plugin, string message, PluginNoticeKind kind) => Ui.Post(() => Ui.Notify(plugin.Name, message, kind switch
    {
        PluginNoticeKind.Success => UiNotice.Success,
        PluginNoticeKind.Warning => UiNotice.Warning,
        PluginNoticeKind.Error => UiNotice.Error,
        _ => UiNotice.Info,
    }));

    /// <summary>Throws to the plugin when no workspace is open: tabs belong to a workspace.</summary>
    public Task OpenDocumentAsync(PluginIdentity plugin, string documentId, string? argument, CancellationToken ct) =>
        Ui.InvokeAsync(() =>
        {
            if (Main?.Workspace is not { } workspace) throw new InvalidOperationException("No workspace is open, so there is nowhere to show a document.");
            var declared = PluginService.Current?.ManifestOf(plugin.Id)?.Contributions.Documents.FirstOrDefault(d => d.Id == documentId);
            workspace.OpenPluginDocument(plugin.Id, documentId, declared?.Title ?? documentId, declared?.Icon, argument);
        }).WaitAsync(ct);

    /// <summary>Plugin log lines, labelled with the plugin, go to the open workspace's console and the --perf log.</summary>
    // NOTE: with no workspace open a line reaches only the --perf log; a buffer replayed into the next workspace's console would keep them if plugin authors need it.
    public void Log(PluginIdentity plugin, PluginLogLevel level, string message, Exception? exception)
    {
        var text = exception is null ? message : $"{message} ({exception.GetType().Name}: {exception.Message})";
        Perf.Line($"plugin {plugin.Id} {level}: {text}");
        if (_lines.Count >= MaxQueuedLines) return;
        _lines.Enqueue(new ConsoleEntry(level switch
        {
            PluginLogLevel.Error => ConsoleLevel.Error,
            PluginLogLevel.Warning => ConsoleLevel.Warn,
            _ => ConsoleLevel.Info,
        }, text, plugin.Name, DateTime.Now));
        if (Interlocked.Exchange(ref _flushing, 1) == 0) Ui.Post(Flush, UiPriority.Background);
    }

    void Flush()
    {
        List<ConsoleEntry> batch = [];
        while (batch.Count < LinesPerFlush && _lines.TryDequeue(out var line)) batch.Add(line);
        Main?.Workspace?.Console.Add(batch);
        Volatile.Write(ref _flushing, 0);
        if (!_lines.IsEmpty && Interlocked.Exchange(ref _flushing, 1) == 0) Ui.Post(Flush, UiPriority.Background);
    }
}
