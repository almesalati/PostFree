using System.IO;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Core.Server;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell side of monitors: one local scheduler per open workspace, the Monitors window command, failure toasts.</summary>
public sealed partial class MainViewModel
{
    partial void OnWorkspaceChanged(WorkspaceViewModel? oldValue, WorkspaceViewModel? newValue)
    {
        SwitchRealtime(oldValue, newValue);
        if (oldValue is not null)
        {
            MonitorsWindow.CloseFor(oldValue);
            MonitorScheduler.For(oldValue)?.Dispose();
        }
        if (newValue is not null)
        {
            var root = Path.GetFullPath(newValue.Workspace.Root);
            var scheduler = MonitorScheduler.Start(newValue, session,
                () => settings.ServerWorkspaces.TryGetValue(root, out var id) ? id : null);
            scheduler.RunCompleted += OnMonitorRun;
        }
        ShellWorkspaceChanged(oldValue, newValue);
    }

    static void OnMonitorRun(MonitorModel monitor, MonitorRunDto run)
    {
        if (run.FailedTests > 0 || run.Errors > 0)
            MonitorsWindow.NotifyFailure($"Monitor \"{monitor.Name}\" failed", $"{run.FailedTests} failed test(s), {run.Errors} error(s)");
    }

    [RelayCommand]
    void OpenMonitors()
    {
        if (Workspace is not null) MonitorsWindow.Open(Workspace, null);
    }
}
