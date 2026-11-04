using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell commands of the script library (Workspace → Scripts, the command palette).</summary>
public sealed partial class MainViewModel
{
    /// <summary>Dock content id of the Scripts sidebar pane.</summary>
    public const string ScriptsPanel = "scriptspane";

    [RelayCommand] Task NewLibraryScript() => Workspace?.Scripts.NewScriptCommand.ExecuteAsync(null) ?? Task.CompletedTask;
    [RelayCommand] Task NewLibrarySqlScript() => Workspace?.Scripts.NewSqlScriptCommand.ExecuteAsync(null) ?? Task.CompletedTask;
    [RelayCommand] Task NewLibraryFolder() => Workspace?.Scripts.NewFolderCommand.ExecuteAsync(null) ?? Task.CompletedTask;
}
