using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Terminal;
using PostFree.Desktop.Shortcuts;

namespace PostFree.Desktop.ViewModels;

/// <summary>Tools > New terminal: local shells in terminal tabs.</summary>
public sealed partial class MainViewModel
{
    /// <summary>The shells installed here, looked for once on the pool (it runs <c>wsl.exe -l -q</c> on Windows).</summary>
    static readonly Lazy<Task<IReadOnlyList<ShellProfile>>> DetectedShells = new(() => Task.Run(ShellProfiles.Detect));

    /// <summary>The settings' own shells, then the detected ones (those found so far: the menu lists them without waiting).</summary>
    IReadOnlyList<ShellProfile> KnownShells() =>
        ShellProfiles.Merge(settings.Terminal.Profiles, DetectedShells.Value is { IsCompletedSuccessfully: true } done ? done.Result : []);

    IEnumerable<ShellCommand> TerminalCommands() =>
    [
        new("Tools/New terminal", NewTerminalCommand, AppShortcuts.NewTerminal, null, "WindowConsole20"),
        new("Tools/New terminal with", null) { Items = ShellCommands },
    ];

    IEnumerable<ShellCommand> ShellCommands() => KnownShells().Select(p =>
        new ShellCommand($"Tools/New terminal with/{p.Name.Replace('/', '∕')}", NewTerminalCommand, null, p.Name, "WindowConsole20")
        {
            IsChecked = () => string.Equals(p.Name, settings.Terminal.DefaultProfile, StringComparison.OrdinalIgnoreCase),
        });

    /// <summary>A terminal tab with the named shell (remembered as the default), or the default one.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    async Task NewTerminal(string? shell)
    {
        if (Workspace is not { } ws) return;
        var shells = ShellProfiles.Merge(settings.Terminal.Profiles, await DetectedShells.Value);
        if (ShellProfiles.Pick(shells, shell ?? settings.Terminal.DefaultProfile) is not { } profile)
        {
            await Ui.AlertAsync("New terminal", "No shell was found on this computer.");
            return;
        }
        if (shell is not null && !string.Equals(settings.Terminal.DefaultProfile, profile.Name, StringComparison.Ordinal))
        {
            settings.Terminal.DefaultProfile = profile.Name;
            settings.Save();
        }
        if (Workspace == ws) ws.OpenLocalTerminal(profile);
    }

    /// <summary>Starts looking for shells in the background, so the New terminal with menu has them when it first opens.</summary>
    public static void WarmShells() => _ = DetectedShells.Value;
}
