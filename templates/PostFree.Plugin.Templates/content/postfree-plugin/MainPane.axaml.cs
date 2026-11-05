using Avalonia.Controls;
using Avalonia.Interactivity;
using PostFree.Plugins;

namespace PostFreePluginTemplate;

public sealed partial class MainPane : UserControl
{
    readonly IPluginContext? _context;

    /// <summary>For the XAML previewer.</summary>
    public MainPane() => InitializeComponent();

    public MainPane(IPluginContext context) : this() => _context = context;

    void SayHello_Click(object? sender, RoutedEventArgs e) => _context?.Host.ShowNotice($"Hello from {_context.Plugin.Name}");
}
