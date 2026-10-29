using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell commands of the infrastructure inventory (Workspace → Infrastructure).</summary>
public sealed partial class MainViewModel
{
    [RelayCommand] void OpenInfrastructure(InfraView view) => Workspace?.OpenInfrastructure(view);

    [RelayCommand] Task CheckAllServices() => Workspace?.Infra.CheckAllServicesAsync() ?? Task.CompletedTask;
}
