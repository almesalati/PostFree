using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>A missing variable's row: its name, where it is used, and a note when a script may set it.</summary>
public sealed record MissingVariableRow(string Name, string UsedIn, string Note, TreeItem First);

/// <summary>
/// Check variables (Workspace menu): with the environment picked (the active one first), the <c>{{variables}}</c> requests use that
/// nothing defines, and the variables nothing uses. Analyzed on the pool; double-click a missing one to open the first request using it.
/// </summary>
public sealed partial class VariablesCheckViewModel : ObservableObject
{
    readonly WorkspaceViewModel _ws;
    CancellationTokenSource? _run;

    public VariablesCheckViewModel(WorkspaceViewModel ws)
    {
        _ws = ws;
        Environments = [.. ws.EnvironmentOptions];
        Environment = ws.SelectedEnvironment;
    }

    public static void Open(WorkspaceViewModel ws) => Ui.Show(new VariablesCheckViewModel(ws));

    public string Title => "Check variables";
    public IReadOnlyList<EnvironmentModel> Environments { get; }
    [ObservableProperty] public partial EnvironmentModel? Environment { get; set; }
    [ObservableProperty] public partial IReadOnlyList<MissingVariableRow> Missing { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<UnusedVariable> Unused { get; private set; } = [];
    [ObservableProperty] public partial string Summary { get; private set; } = "Checking…";
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    /// <summary>The last analysis (tests await it).</summary>
    internal Task Checking { get; private set; } = Task.CompletedTask;

    partial void OnEnvironmentChanged(EnvironmentModel? value) => Checking = CheckAsync();

    [RelayCommand] Task Refresh() => Checking = CheckAsync();

    async Task CheckAsync()
    {
        _run?.Cancel();
        var run = _run = new CancellationTokenSource();
        var env = Environment == WorkspaceViewModel.NoEnvironment ? null : Environment;
        var values = env is null ? null : _ws.State.CurrentValues(env.Id);
        var workspace = _ws.Workspace;
        IsBusy = true;
        try
        {
            var report = await Task.Run(() => VariableUsage.Analyze(workspace, env, values));
            if (run.IsCancellationRequested) return;
            Missing = [.. report.Missing.Select(m => new MissingVariableRow(m.Name,
                m.UsedIn.Count == 1 ? Path(m.UsedIn[0]) : $"{Path(m.UsedIn[0])} and {m.UsedIn.Count - 1} more",
                m.MaybeSetByScript ? "a script may set it" : "", m.UsedIn[0]))];
            Unused = report.Unused;
            Summary = Missing.Count + Unused.Count == 0 ? "Every variable used is defined, and every one defined is used."
                : $"{Missing.Count} missing, {Unused.Count} unused, with {Environment?.Name ?? "no environment"}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Summary = ex.Message;
        }
        finally { if (!run.IsCancellationRequested) IsBusy = false; }
    }

    static string Path(TreeItem item) => string.Join(" / ", item.Chain().Select(i => i.Name));

    /// <summary>Double-click a missing variable: open the first request (or folder, collection) that uses it.</summary>
    [RelayCommand] void Open(MissingVariableRow? row) { if (row is not null) _ws.Open(row.First); }
}
