using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A JavaScript module of the script library (scripts/…js) in an editor tab. Ctrl+S writes it back (on the pool); the tab reloads
/// from disk when the library changes underneath it (a pull, a teammate) unless it has edits.
/// </summary>
public sealed partial class ScriptFileTabViewModel : TabViewModel
{
    public ScriptFileTabViewModel(WorkspaceViewModel owner, string path, string code) : base(owner)
    {
        Path = path;
        Title = System.IO.Path.GetFileName(path);
        LoadFields(code);
    }

    /// <summary>The file under scripts/ ('/' separated).</summary>
    public string Path { get; private set; }

    public string Location => $"{WorkspaceStore.ScriptsDir}/{Path}";

    /// <summary>The line a request script uses to load this module.</summary>
    public string RequireLine => $"require('{ScriptLibraryViewModel.RequireName(Path)}')";

    [ObservableProperty] public partial string Code { get; set; } = "";

    protected override bool IsModelProperty(string? name) => name == nameof(Code);
    protected override object SnapshotModel() => Code;
    protected override void Fill(object source) => Code = (string)source;
    protected override object ParseDraft(string json) => JsonSerializer.Deserialize<string>(json) ?? "";

    protected override void SaveCore() => _ = WriteAsync(Path, Code);

    async Task WriteAsync(string path, string code)
    {
        try
        {
            await Task.Run(() => Owner.Store.SaveScript(path, code));
            Owner.Changed($"Update script {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            IsDirty = true; // still unsaved
            _ = Ui.AlertAsync("Script library", ex.Message);
        }
    }

    public override async Task<bool> SaveForCloseAsync()
    {
        try
        {
            await Task.Run(() => Owner.Store.SaveScript(Path, Code));
            Owner.Changed($"Update script {Path}");
            IsDirty = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _ = Ui.AlertAsync("Script library", ex.Message);
            return false;
        }
    }

    /// <summary>The file was renamed or its folder moved (Scripts pane): the tab follows.</summary>
    public void Relocate(string path)
    {
        Path = path;
        Title = System.IO.Path.GetFileName(path);
        OnPropertyChanged(nameof(Location));
        OnPropertyChanged(nameof(RequireLine));
        Owner.SessionChanged();
    }

    /// <summary>Shows the file as it is on disk now, unless the tab has edits (or the file is gone).</summary>
    public async Task ReloadIfCleanAsync()
    {
        if (IsDirty) return;
        string code;
        try { code = await Task.Run(() => Owner.Store.ReadScript(Path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return; }
        if (!IsDirty && code != Code) LoadFields(code);
    }

    [RelayCommand] Task CopyRequire() => Ui.CopyTextAsync(RequireLine);
}
