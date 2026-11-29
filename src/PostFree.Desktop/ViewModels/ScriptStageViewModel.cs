using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

/// <summary>One editable script step.</summary>
public sealed partial class ScriptStepViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial string Name { get; set; } = "";

    [ObservableProperty] public partial string Code { get; set; } = "";
    [ObservableProperty] public partial bool Enabled { get; set; } = true;

    /// <summary>1-based position in the stage (kept by <see cref="ScriptStageViewModel"/>), for unnamed steps.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial int Number { get; set; }

    /// <summary>Same label the runner uses in console lines and errors.</summary>
    public string DisplayName => Name.Length > 0 ? Name : $"Step {Number}";

    public ScriptStep ToModel() => new() { Name = Name.Trim(), Code = Code, Enabled = Enabled };

    // ---- Problems: a syntax error found while typing, else where the last send failed in this step ----

    /// <summary>What the error bar under the editor shows; a new instance per check, so the editor redraws its underline.</summary>
    [ObservableProperty] public partial ScriptProblem? Problem { get; private set; }

    (int Line, int Column, string Message)? _syntax, _run;
    string? _runCode;
    bool _watched;
    CancellationTokenSource? _check;

    /// <summary>Starts checking this step's code (it's in the editor): steps never shown are never parsed.</summary>
    public void Watch()
    {
        if (_watched) return;
        _watched = true;
        ScheduleCheck();
    }

    /// <summary>The last send failed at this line of this step (kept until the code is edited); null clears it.</summary>
    public void SetRunError((int Line, int Column, string Message)? error)
    {
        (_run, _runCode) = (error, Code);
        Show();
    }

    partial void OnCodeChanged(string value)
    {
        if (_watched) ScheduleCheck();
        if (_run is not null && value != _runCode) SetRunError(null);
    }

    async void ScheduleCheck()
    {
        _check?.Cancel();
        var code = Code;
        if (string.IsNullOrWhiteSpace(code))
        {
            _syntax = null;
            Show();
            return;
        }
        var cts = _check = new CancellationTokenSource();
        try
        {
            await Task.Delay(300, cts.Token);
            var result = await Task.Run(() => ScriptEngine.SyntaxError(code), cts.Token);
            if (cts.IsCancellationRequested) return;
            _syntax = result;
            Show();
        }
        catch (OperationCanceledException) { }
    }

    void Show() => Problem = _syntax is var (l, c, m) ? new ScriptProblem(l, c, m, false)
        : _run is var (rl, rc, rm) ? new ScriptProblem(rl, rc, rm, true)
        : null;
}

/// <summary>A problem in a script step at a 1-based line and column: a syntax error, or (<paramref name="FromRun"/>) the last send's error.</summary>
public sealed class ScriptProblem(int line, int column, string message, bool fromRun)
{
    public int Line { get; } = line;
    public int Column { get; } = column;
    public string Message { get; } = message;
    public bool FromRun { get; } = fromRun;
    public string Text => FromRun ? $"The last send failed here, line {Line}: {Message}" : $"Syntax error, line {Line}: {Message}";
}

/// <summary>An enabled step of a parent folder or collection that runs before (pre-request) or after (post-response) this item's own.</summary>
public sealed record InheritedStep(TreeItem Owner, string Name)
{
    public string OwnerName => Owner.Name;
}

/// <summary>The ordered steps of one stage plus the read-only steps inherited from the parent chain.</summary>
public sealed partial class ScriptStageViewModel : ObservableObject
{
    public ScriptStageViewModel(ScriptStage stage)
    {
        Stage = stage;
        Steps.CollectionChanged += (_, _) =>
        {
            for (var i = 0; i < Steps.Count; i++) Steps[i].Number = i + 1;
            OnPropertyChanged(nameof(IsEmpty));
        };
    }

    public ScriptStage Stage { get; }
    public string Title => Stage == ScriptStage.PreRequest ? "Pre-request" : "Post-response";
    public string EmptyText => Stage == ScriptStage.PreRequest
        ? "No pre-request steps. Add one to prepare the request."
        : "No post-response steps. Add one to test the response.";

    /// <summary>Raises the owner's <see cref="ScriptsViewModel.Changed"/> on add/remove/move and any step edit.</summary>
    public TrackedCollection<ScriptStepViewModel> Steps { get; } = [];
    public bool IsEmpty => Steps.Count == 0;

    /// <summary>Not part of the model: selecting never marks the tab dirty.</summary>
    [ObservableProperty] public partial ScriptStepViewModel? SelectedStep { get; set; }
    /// <summary>True while this stage's selected step is the one in the editor.</summary>
    [ObservableProperty] public partial bool IsActive { get; set; }

    partial void OnSelectedStepChanged(ScriptStepViewModel? value)
    {
        if (value is null) IsActive = false;
        value?.Watch();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInherited))]
    public partial IReadOnlyList<InheritedStep> Inherited { get; set; } = [];
    public bool HasInherited => Inherited.Count > 0;

    public void Load(ScriptSet scripts)
    {
        var selected = SelectedStep is null ? -1 : Steps.IndexOf(SelectedStep);
        Steps.ReplaceAll(scripts.Steps(Stage).Select(s => new ScriptStepViewModel { Name = s.Name ?? "", Code = s.Code ?? "", Enabled = s.Enabled }));
        SelectedStep = selected >= 0 && selected < Steps.Count ? Steps[selected] : null;
    }

    public void LoadInherited(IEnumerable<TreeItem> parents) =>
        Inherited = [.. parents.SelectMany(p => p.Scripts.Steps(Stage).Select((s, i) => (s, i)).Where(x => x.s.Enabled)
            .Select(x => new InheritedStep(p, x.s.Label(x.i))))];

    public IEnumerable<ScriptStep> ToModel() => Steps.Select(s => s.ToModel());

    [RelayCommand]
    void Add()
    {
        var step = new ScriptStepViewModel();
        Steps.Insert(SelectedStep is { } s ? Steps.IndexOf(s) + 1 : Steps.Count, step);
        SelectedStep = step;
    }

    [RelayCommand]
    void Remove(ScriptStepViewModel? step)
    {
        if ((step ?? SelectedStep) is not { } s) return;
        var i = Steps.IndexOf(s);
        Steps.Remove(s);
        if (SelectedStep is null || SelectedStep == s) SelectedStep = Steps.Count == 0 ? null : Steps[Math.Min(i, Steps.Count - 1)];
    }

    [RelayCommand] void MoveUp(ScriptStepViewModel? step) => MoveBy(step, -1);
    [RelayCommand] void MoveDown(ScriptStepViewModel? step) => MoveBy(step, 1);

    void MoveBy(ScriptStepViewModel? step, int delta)
    {
        if ((step ?? SelectedStep) is not { } s) return;
        var i = Steps.IndexOf(s);
        Move(i, i + delta);
    }

    /// <summary>Drag and drop / keyboard reorder. Keeps the moved step selected.</summary>
    public void Move(int from, int to)
    {
        if (from < 0 || from >= Steps.Count || to < 0 || to >= Steps.Count || from == to) return;
        var s = Steps[from];
        Steps.Move(from, to);
        SelectedStep = s;
    }

    [RelayCommand]
    void ToggleEnabled(ScriptStepViewModel? step)
    {
        if ((step ?? SelectedStep) is { } s) s.Enabled = !s.Enabled;
    }

    /// <summary>Renames the selected step; empty means unnamed ("Step n").</summary>
    [RelayCommand]
    void Rename(string? name)
    {
        if (SelectedStep is { } s) s.Name = name?.Trim() ?? "";
    }
}

/// <summary>
/// Scripts tab of a request or folder: run order is inherited pre-request → own pre-request → send → inherited post-response →
/// own post-response. Edits raise <see cref="Changed"/>; the tab marks itself dirty and saves through its usual path.
/// </summary>
public sealed partial class ScriptsViewModel : ObservableObject
{
    readonly WorkspaceViewModel _owner;

    public ScriptsViewModel(WorkspaceViewModel owner)
    {
        _owner = owner;
        foreach (var stage in new[] { PreRequest, PostResponse })
        {
            stage.Steps.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            stage.PropertyChanged += (sender, e) =>
            {
                if (e.PropertyName == nameof(ScriptStageViewModel.IsActive)) OnPropertyChanged(nameof(HasSelection));
                if (e.PropertyName != nameof(ScriptStageViewModel.SelectedStep) || sender is not ScriptStageViewModel { SelectedStep: not null } s) return;
                var other = s == PreRequest ? PostResponse : PreRequest;
                other.SelectedStep = null;
                other.IsActive = false;
                s.IsActive = true;
            };
        }
    }

    public ScriptStageViewModel PreRequest { get; } = new(ScriptStage.PreRequest);
    public ScriptStageViewModel PostResponse { get; } = new(ScriptStage.PostResponse);

    public event EventHandler? Changed;

    /// <summary>A step is in the editor (else the editor pane shows a hint).</summary>
    public bool HasSelection => PreRequest.IsActive || PostResponse.IsActive;

    public bool HasAny => PreRequest.Steps.Concat(PostResponse.Steps).Any(s => s.Code.Length > 0);

    /// <summary>Loads own steps from <paramref name="scripts"/> (saved or draft) and inherited ones from <paramref name="item"/>'s parents.</summary>
    public void Load(TreeItem item, ScriptSet scripts)
    {
        PreRequest.Load(scripts);
        PostResponse.Load(scripts);
        RefreshInherited(item);
        if (PreRequest.SelectedStep is null && PostResponse.SelectedStep is null)
        {
            if (PreRequest.Steps.Count > 0) PreRequest.SelectedStep = PreRequest.Steps[0];
            else if (PostResponse.Steps.Count > 0) PostResponse.SelectedStep = PostResponse.Steps[0];
        }
    }

    public void RefreshInherited(TreeItem item)
    {
        var parents = item.Parent?.Chain() ?? [];
        PreRequest.LoadInherited(parents);
        PostResponse.LoadInherited(parents);
    }

    public ScriptSet ToModel()
    {
        var set = new ScriptSet();
        set.SetSteps(ScriptStage.PreRequest, PreRequest.ToModel());
        set.SetSteps(ScriptStage.PostResponse, PostResponse.ToModel());
        return set;
    }

    /// <summary>The link on an inherited step: opens that folder's or collection's tab.</summary>
    [RelayCommand]
    void OpenOwner(TreeItem? item)
    {
        if (item is not null) _owner.Open(item);
    }
}
