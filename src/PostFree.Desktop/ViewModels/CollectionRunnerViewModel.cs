using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

/// <summary>Collection runner for a collection or folder, against the workspace's active environment or the one picked in the window.</summary>
public sealed partial class CollectionRunnerViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    readonly WorkspaceViewModel owner;
    readonly Folder folder;

    public CollectionRunnerViewModel(WorkspaceViewModel owner, Folder folder)
    {
        (this.owner, this.folder) = (owner, folder);
        RequestCount = CollectionRunner.Order(folder).Count;
        RefreshEnvironment();
        WeakReferenceMessenger.Default.Register(this);
    }

    /// <summary>Modeless, so the user can keep working while a run is in progress; closing the window cancels the run.</summary>
    public static void Open(WorkspaceViewModel workspace, Folder folder)
    {
        var vm = new CollectionRunnerViewModel(workspace, folder);
        workspace.PropertyChanged += vm.OnOwnerChanged;
        Ui.Show(vm, () =>
        {
            workspace.PropertyChanged -= vm.OnOwnerChanged;
            vm.Cancel();
        });
    }

    void OnOwnerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedEnvironment)) RefreshEnvironment();
    }

    Guid? _pickedEnvironment;

    /// <summary>What the picker offers: no environment, and those that apply to the collection.</summary>
    public IReadOnlyList<EnvironmentModel> Environments { get; private set => SetProperty(ref field, value); } = [];

    /// <summary>The environment of the next run: the workspace's active one until another is picked here (which leaves the active one alone).</summary>
    public EnvironmentModel? Environment
    {
        get => Environments.FirstOrDefault(e => e.Id == _pickedEnvironment) ?? owner.EnvironmentFor(folder) ?? WorkspaceViewModel.NoEnvironment;
        set
        {
            if (value is null || value == Environment) return; // null: the picker while its list is replaced
            _pickedEnvironment = value.Id;
            OnPropertyChanged();
        }
    }

    /// <summary>Follows the workspace; during a run the picker keeps the one it started with.</summary>
    void RefreshEnvironment()
    {
        if (IsRunning) return;
        List<EnvironmentModel> now = [WorkspaceViewModel.NoEnvironment, .. owner.Workspace.Environments.Where(e => e.AppliesTo(folder.Collection))];
        if (!now.SequenceEqual(Environments)) Environments = now;
        OnPropertyChanged(nameof(Environment));
    }

    /// <summary>Keeps the header current while the window is open; a run in progress uses what it started with.</summary>
    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace != owner) return;
        if (m.Kind == ChangeKind.Deleted && m.Item == folder) { Cancel(); return; }
        if (m.Item is TreeItem or null) RequestCount = CollectionRunner.Order(folder).Count;
        OnPropertyChanged(nameof(Title));
        RefreshEnvironment();
    }

    IReadOnlyList<IReadOnlyDictionary<string, string>>? _data;
    CancellationTokenSource? _cts;

    public string Title => $"Run \"{folder.Name}\"";
    [ObservableProperty] public partial int RequestCount { get; private set; }

    /// <summary>0 = one iteration per data row (or 1 without data).</summary>
    [ObservableProperty] public partial int Iterations { get; set; } = 1;
    [ObservableProperty] public partial int DelayMs { get; set; }
    [ObservableProperty] public partial bool StopOnError { get; set; }
    [ObservableProperty] public partial string DataFile { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(CancelCommand))]
    public partial bool IsRunning { get; private set; }

    public bool CanRun => !IsRunning;

    [ObservableProperty] public partial string Summary { get; private set; } = "";

    public ObservableCollection<RunRow> Results { get; } = [];

    [RelayCommand]
    async Task BrowseData()
    {
        if (await Ui.PickOpenFileAsync("Choose a data file", "Data files (*.csv;*.json)|*.csv;*.json|All files|*.*") is not { } file) return;
        try
        {
            var text = await File.ReadAllTextAsync(file);
            _data = Path.GetExtension(file).Equals(".json", StringComparison.OrdinalIgnoreCase)
                ? CollectionRunner.ParseJsonData(text)
                : CollectionRunner.ParseCsv(text);
            DataFile = $"{Path.GetFileName(file)} ({_data.Count} rows)";
            Iterations = Math.Max(1, _data.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            _data = null;
            DataFile = "";
            await Ui.AlertAsync("PostFree", $"Could not read the data file: {ex.Message}");
        }
    }

    [RelayCommand]
    void ClearData()
    {
        _data = null;
        DataFile = "";
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    async Task Run()
    {
        Results.Clear();
        (_passed, _failed, _errors) = (0, 0, 0);
        var picked = Environment;
        var env = owner.EnvironmentFor(folder, picked);
        var vars = owner.CreateVariableContext(folder, picked);
        var before = ScopeSnapshot.Of(vars);
        var options = new CollectionRunOptions(Math.Max(0, Iterations), _data, Math.Max(0, DelayMs), StopOnError);
        // Rows are made on the runner's thread and queued; the UI takes them in batches at most once per frame, so a fast run
        // (hundreds of requests a second) costs one small layout per frame instead of one dispatcher job and layout per result.
        var pending = new ConcurrentQueue<RunRow>();
        var console = new ConcurrentQueue<IReadOnlyList<ConsoleEntry>>();
        var sw = Stopwatch.StartNew();
        using var cts = _cts = new CancellationTokenSource();
        IsRunning = true;
        Summary = "Running…";
        var flush = Ui.StartTimer(TimeSpan.FromMilliseconds(16), () => Flush(pending, console, null));
        try
        {
            var summary = await Task.Run(() => new CollectionRunner(owner.Runner, PluginService.SendInRunAsync).RunAsync(folder, vars, options, new QueueProgress(pending, console), cts.Token), cts.Token);
            Flush(pending, console, $"Finished in {Ms(summary.Duration)}");
        }
        catch (OperationCanceledException)
        {
            Flush(pending, console, $"Cancelled after {Ms(sw.Elapsed)}");
        }
        finally
        {
            flush.Dispose();
            _cts = null;
            IsRunning = false;
            RefreshEnvironment();
            owner.PersistScriptChanges(vars, before, folder, env);
            owner.SaveCookies();
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Cancel() => _cts?.Cancel();

    /// <summary>Opens the row's request in the main window (double-click, Enter).</summary>
    [RelayCommand]
    void OpenRequest(RunRow row)
    {
        if (owner.FindItem(row.RequestId) is { } request) owner.Open(request); // deleted meanwhile: nothing to open
    }

    int _passed, _failed, _errors;

    /// <summary>Moves the queued rows into <see cref="Results"/> (and their console rows into the workspace console) and updates the
    /// running totals; <paramref name="state"/> ends the run.</summary>
    void Flush(ConcurrentQueue<RunRow> pending, ConcurrentQueue<IReadOnlyList<ConsoleEntry>> console, string? state)
    {
        while (console.TryDequeue(out var entries)) owner.Console.Add(entries);
        if (pending.IsEmpty && state is null) return;
        while (pending.TryDequeue(out var row))
        {
            Results.Add(row);
            (_passed, _failed, _errors) = (_passed + row.Passed, _failed + row.Failed, _errors + (row.Error is null ? 0 : 1));
        }
        Summary = $"{state ?? "Running…"} · {Results.Count} request{S(Results.Count)} · {_passed} passed · {_failed} failed · {_errors} error{S(_errors)}";
    }

    sealed class QueueProgress(ConcurrentQueue<RunRow> queue, ConcurrentQueue<IReadOnlyList<ConsoleEntry>> console) : IProgress<RunResult>
    {
        public void Report(RunResult value)
        {
            queue.Enqueue(RunRow.From(value));
            console.Enqueue(ConsoleEntry.FromRun(value));
        }
    }

    static string S(int n) => n == 1 ? "" : "s";

    static string Ms(TimeSpan t) => ResponseViewModel.Ms(t);
}

/// <summary>One executed request in the runner list. <paramref name="FailedTests"/>: the tests that failed and why, a line each.</summary>
public sealed record RunRow(int Iteration, string Method, string Name, int StatusCode, string Status, string Time, int Passed, int Failed, string? Error,
    Guid RequestId = default, string? FailedTests = null)
{
    public string? Problem => Error ?? FailedTests;

    public static RunRow From(RunResult r) => new(
        r.Iteration + 1,
        r.Request.Method,
        r.Request.Name,
        r.Response?.StatusCode ?? 0,
        r.Response is { } res ? $"{res.StatusCode} {res.ReasonPhrase}".Trim() : "Error",
        r.Response is { } t ? ResponseViewModel.Ms(t.Elapsed) : "",
        r.Tests.Count(t => t.Passed),
        r.Tests.Count(t => !t.Passed),
        r.Error,
        r.Request.Id,
        r.Tests.Any(t => !t.Passed) ? string.Join("\n", r.Tests.Where(t => !t.Passed).Select(t => t.Error is { Length: > 0 } e ? $"{t.Name}: {e}" : t.Name)) : null);
}
