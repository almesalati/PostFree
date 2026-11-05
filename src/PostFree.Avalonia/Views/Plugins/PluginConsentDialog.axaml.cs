using Avalonia.Interactivity;

namespace PostFree.Desktop.Views;

/// <summary>Consent before a plugin installs (<see cref="ViewModels.PluginConsentViewModel"/>). Dialog result: true = Install; null = Cancel.</summary>
public partial class PluginConsentDialog : ToolWindow
{
    public PluginConsentDialog() => InitializeComponent();

    void Install_Click(object? sender, RoutedEventArgs e) => Close(true);
}
