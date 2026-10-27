using System.Collections.ObjectModel;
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

/// <summary>Collection runner for a collection or folder, against the workspace's active environment.</summary>
public sealed partial class CollectionRunnerViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    readonly WorkspaceViewModel owner;
    readonly Folder folder;

    public CollectionRunnerViewModel(WorkspaceViewModel owner, Folder folder)
    {
        (this.owner, this.folder) = (owner, folder);
        RequestCount = CollectionRunner.Order(folder).Count;
        WeakReferenceMessenger.Default.Register(this);
    }

    /// <summary>Modeless, so the user can keep working while a run is in progress; closing the window cancels the run.</summary>
    public static void Open(WorkspaceViewModel workspace, Folder folder)
    {
        var vm = new CollectionRunnerViewModel(workspace, folder);
        Ui.Show(vm, vm.Cancel);
    }

    /// <summary>Keeps the header current while the window is open; a run in progress uses what it started with.</summary>
    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace != owner) return;
        if (m.Kind == ChangeKind.Deleted && m.Item == folder) { Cancel(); return; }
        if (m.Item is TreeItem or null) RequestCount = CollectionRunner.Order(folder).Count;
        OnPropertyChanged(nameof(Title));
    }

    IReadOnlyList<IReadOnlyDictionary<string, string>>? _data;
    CancellationTokenSource? _cts;

    public string Title => $"Run \"{folder.Name}\"";
    public string EnvironmentName => owner.ActiveEnvironment?.Name ?? "No environment";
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
        var vars = owner.CreateVariableContext(folder);
        var before = new Dictionary<string, string>(vars.Environment);
        var options = new CollectionRunOptions(Math.Max(0, Iterations), _data, Math.Max(0, DelayMs), StopOnError);
        // Progress<T> captures the UI context here, so rows are added on the UI thread.
        var progress = new Progress<RunResult>(r =>
        {
            Results.Add(RunRow.From(r));
            UpdateSummary(null);
        });
        var sw = Stopwatch.StartNew();
        using var cts = _cts = new CancellationTokenSource();
        IsRunning = true;
        Summary = "Running…";
        try
        {
            var summary = await Task.Run(() => new CollectionRunner(owner.Runner).RunAsync(folder, vars, options, progress, cts.Token), cts.Token);
            UpdateSummary($"Finished in {Ms(summary.Duration)}");
        }
        catch (OperationCanceledException)
        {
            UpdateSummary($"Cancelled after {Ms(sw.Elapsed)}");
        }
        finally
        {
            _cts = null;
            IsRunning = false;
            owner.PersistEnvironmentChanges(vars, before);
            owner.SaveCookies();
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Cancel() => _cts?.Cancel();

    void UpdateSummary(string? state)
    {
        var passed = Results.Sum(r => r.Passed);
        var failed = Results.Sum(r => r.Failed);
        var errors = Results.Count(r => r.Error is not null);
        Summary = $"{state ?? "Running…"} · {Results.Count} request{S(Results.Count)} · {passed} passed · {failed} failed · {errors} error{S(errors)}";
    }

    static string S(int n) => n == 1 ? "" : "s";

    static string Ms(TimeSpan t) => t.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";
}

/// <summary>One executed request in the runner list.</summary>
public sealed record RunRow(int Iteration, string Method, string Name, int StatusCode, string Status, string Time, int Passed, int Failed, string? Error)
{
    public static RunRow From(RunResult r) => new(
        r.Iteration + 1,
        r.Request.Method,
        r.Request.Name,
        r.Response?.StatusCode ?? 0,
        r.Response is { } res ? $"{res.StatusCode} {res.ReasonPhrase}".Trim() : "Error",
        r.Response is { } t ? t.Elapsed.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms" : "",
        r.Tests.Count(t => t.Passed),
        r.Tests.Count(t => !t.Passed),
        r.Error);
}
