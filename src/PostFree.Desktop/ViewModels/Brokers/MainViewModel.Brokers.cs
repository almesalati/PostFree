using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell commands of the message brokers (Workspace → Message brokers, the command palette).</summary>
public sealed partial class MainViewModel
{
    /// <summary>Dock content id of the Message brokers sidebar pane.</summary>
    public const string BrokersPanel = "brokerspane";

    [RelayCommand] Task NewBroker() => Workspace?.Brokers.New() ?? Task.CompletedTask;

    [RelayCommand]
    void OpenBroker()
    {
        if (Workspace is not { } ws) return;
        if ((ws.Brokers.Selected ?? ws.Brokers.Brokers.FirstOrDefault()) is { } b) ws.OpenBroker(b);
        else _ = ws.Brokers.New();
    }
}
