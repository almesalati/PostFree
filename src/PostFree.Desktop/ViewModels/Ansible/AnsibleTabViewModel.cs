using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ansible;
using YamlDotNet.Core;

namespace PostFree.Desktop.ViewModels;

/// <summary>What <c>{{ </c> completion and notify completion offer in a tab's fields; replaced whole when the tab re-validates.</summary>
public sealed partial class AnsibleCompletions : ObservableObject
{
    [ObservableProperty] public partial IReadOnlyList<string> Variables { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<string> Handlers { get; set; } = [];

    /// <summary>Facts and magic variables most tasks use, offered after the file's own.</summary>
    public static readonly string[] Common =
    [
        "inventory_hostname", "ansible_host", "ansible_facts", "ansible_distribution", "ansible_os_family", "ansible_hostname", "ansible_default_ipv4",
        "hostvars", "groups", "group_names", "item", "playbook_dir", "role_path", "omit",
    ];
}

/// <summary>
/// Base of the Ansible editor tabs (playbook, inventory, role): the file under ansible/ it edits, the model it builds, the live YAML
/// preview and the "Edit YAML" escape hatch (text that parses back into the model), validation, and saving through the workspace
/// store on the pool. Edits call <see cref="Edited"/>: the tab is dirty, and the preview and issues refresh after a short pause.
/// </summary>
public abstract partial class AnsibleTabViewModel : TabViewModel
{
    int _refresh;

    protected AnsibleTabViewModel(WorkspaceViewModel owner, string path) : base(owner)
    {
        Path = path;
        Title = TitleOf(path);
        Ansible.TreeChanged += OnTreeChanged;
    }

    public AnsibleViewModel Ansible => Owner.Ansible;

    /// <summary>The file (or a role's folder) under ansible/, '/' separated.</summary>
    public string Path { get; private set; }
    public string Location => $"ansible/{Path}";

    /// <summary>A Fluent icon name for the tab header.</summary>
    public abstract string Icon { get; }

    public AnsibleCompletions Completions { get; } = new();

    [ObservableProperty] public partial string YamlPreview { get; private set; } = "";
    [ObservableProperty] public partial bool IsYamlMode { get; set; }
    [ObservableProperty] public partial string YamlText { get; set; } = "";
    [ObservableProperty] public partial string? YamlError { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<AnsibleIssue> Issues { get; private set; } = [];
    [ObservableProperty] public partial string IssueSummary { get; private set; } = "No problems found";
    [ObservableProperty] public partial bool HasIssues { get; private set; }
    [ObservableProperty] public partial bool ShowPreview { get; set; } = true;

    static string TitleOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    // ---- What a tab type supplies ----

    /// <summary>The YAML of what the tab shows (the file, or a role's current part).</summary>
    protected abstract string Render();
    /// <summary>"Edit YAML": parses the text back into the model (throws YamlException / InvalidDataException).</summary>
    protected abstract void ApplyYaml(string yaml);
    /// <summary>Reads and parses the file(s) (pool).</summary>
    protected abstract object Read();
    /// <summary>Takes a model <see cref="Read"/> returned (UI thread).</summary>
    protected abstract void Load(object model);
    /// <summary>What saving writes: a closure for the pool, built from the model on the UI thread.</summary>
    protected abstract Action Writer();
    /// <summary>A text that changes whenever what a model would write changes (a reload of the same content is skipped).</summary>
    protected abstract string SnapshotOf(object model);
    /// <summary>The model the tab edits now.</summary>
    protected abstract object Model { get; }
    string Snapshot() => SnapshotOf(Model);
    protected abstract IReadOnlyList<AnsibleIssue> Validate(AnsibleContext context);
    /// <summary>Variables and handlers the fields complete (own vars first).</summary>
    protected abstract (IEnumerable<string> Vars, IEnumerable<string> Handlers) CompletionNames(AnsibleContext context);

    // ---- TabViewModel ----

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Snapshot();
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => JsonSerializer.Deserialize<string>(json) ?? "";

    /// <summary>Reads the file on the pool and shows it; false (with an alert) when it can't be read or parsed.</summary>
    public async Task<bool> LoadAsync()
    {
        object model;
        try { model = await Task.Run(Read); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or YamlException or InvalidDataException)
        {
            _ = Ui.AlertAsync("Ansible", $"ansible/{Path}: {ex.Message}");
            return false;
        }
        Load(model);
        IsDirty = false;
        Refresh();
        return true;
    }

    /// <summary>A builder edit: the tab is dirty; preview and validation follow after a short pause (one refresh per burst of edits).</summary>
    public void Edited()
    {
        MarkDirty();
        var n = ++_refresh;
        _ = RefreshSoonAsync(n);
    }

    async Task RefreshSoonAsync(int n)
    {
        await Task.Delay(150);
        if (n == _refresh) Refresh();
    }

    void OnTreeChanged() => Refresh();

    /// <summary>The preview now; issues and completions once the shared context (inventories, roles) is read.</summary>
    // NOTE: rendering and validating run on the UI thread, once per pause in editing: 5 + 8 ms for a 1,000-task playbook. The model
    // is mutated on the UI thread, so moving them to the pool needs a snapshot (a deep clone) of the model first; do that if
    // playbooks of several thousand tasks show up.
    protected void Refresh() => _ = RefreshAsync();

    async Task RefreshAsync()
    {
        var t0 = Perf.Now;
        if (!IsYamlMode) YamlPreview = Render();
        var n = _refresh;
        var context = await Ansible.ContextAsync();
        if (n != _refresh) return; // edited meanwhile: the next refresh does it
        var issues = Validate(context);
        Issues = issues;
        var errors = issues.Count(i => i.IsError);
        HasIssues = issues.Count > 0;
        IssueSummary = issues.Count == 0 ? "No problems found" : $"{errors} error{(errors == 1 ? "" : "s")}, {issues.Count - errors} warning{(issues.Count - errors == 1 ? "" : "s")}";
        var (vars, handlers) = CompletionNames(context);
        Completions.Variables = [.. vars.Concat(AnsibleCompletions.Common).Distinct(StringComparer.Ordinal)];
        Completions.Handlers = [.. handlers.Distinct(StringComparer.Ordinal)];
        OnIssuesChanged();
        Perf.Log($"ansible refresh {Path}", t0);
    }

    /// <summary>Issues changed (or rows were rebuilt): rows update their markers.</summary>
    protected virtual void OnIssuesChanged() { }

    internal void MarkIssues() => OnIssuesChanged();

    /// <summary>A problem in the list was clicked: show where it is.</summary>
    [RelayCommand]
    void RevealIssue(AnsibleIssue? issue)
    {
        if (issue is null) return;
        if (IsYamlMode) IsYamlMode = false;
        Reveal(issue);
    }

    protected virtual void Reveal(AnsibleIssue issue) { }

    // ---- YAML escape hatch ----

    bool _stayInYaml;

    partial void OnIsYamlModeChanged(bool value)
    {
        if (value && _stayInYaml) return; // back in after a failed apply: keep the text and its error
        if (value)
        {
            YamlText = Render();
            YamlError = null;
        }
        else if (!TryApplyYaml())
        {
            // A parse error: stay in the text until it's fixed.
            _stayInYaml = true;
            try { IsYamlMode = true; }
            finally { _stayInYaml = false; }
        }
    }

    partial void OnYamlTextChanged(string value) => YamlError = null;

    /// <summary>Parses the YAML text back into the builder; false (with <see cref="YamlError"/>) when it doesn't parse.</summary>
    public bool TryApplyYaml()
    {
        if (YamlText == Render()) return true;
        try { ApplyYaml(YamlText); }
        catch (Exception ex) when (ex is YamlException or InvalidDataException)
        {
            YamlError = ex.Message;
            return false;
        }
        YamlError = null;
        Edited();
        return true;
    }

    [RelayCommand] void ApplyYamlText() => TryApplyYaml();

    [RelayCommand] Task CopyYaml() => Ui.CopyTextAsync(IsYamlMode ? YamlText : Render());

    // ---- Save ----

    protected override void SaveCore() => _ = WriteAsync();

    async Task<bool> WriteAsync()
    {
        if (IsYamlMode && !TryApplyYaml())
        {
            IsDirty = true;
            return false;
        }
        var write = Writer();
        try
        {
            await Task.Run(write);
            Owner.Changed($"Update ansible/{Path}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            IsDirty = true; // still unsaved
            _ = Ui.AlertAsync("Ansible", ex.Message);
            return false;
        }
    }

    public override async Task<bool> SaveForCloseAsync()
    {
        var ok = await WriteAsync();
        if (ok) IsDirty = false;
        return ok;
    }

    /// <summary>The file was renamed (Ansible pane): the tab follows.</summary>
    public void Relocate(string path)
    {
        Path = path;
        Title = TitleOf(path);
        OnPropertyChanged(nameof(Location));
        OnRelocated();
        Owner.SessionChanged();
    }

    protected virtual void OnRelocated() { }

    /// <summary>Shows the file as it is on disk now (a pull, a teammate), unless the tab has edits or it is what we saved.</summary>
    public async Task ReloadIfCleanAsync()
    {
        if (IsDirty) return;
        object model;
        try { model = await Task.Run(Read); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or YamlException or InvalidDataException) { return; }
        if (IsDirty || SnapshotOf(model) == Snapshot()) return;
        Load(model);
        Refresh();
    }

    [RelayCommand] void Run() => Owner.OpenAnsibleRun(RunTarget);

    /// <summary>What Run opens a run tab for (the playbook; a role or inventory: the first playbook).</summary>
    protected virtual string? RunTarget => null;

    public override void OnClosed()
    {
        Ansible.TreeChanged -= OnTreeChanged;
        base.OnClosed();
    }
}
