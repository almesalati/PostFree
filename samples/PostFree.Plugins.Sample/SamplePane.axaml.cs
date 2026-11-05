using Avalonia.Controls;
using Avalonia.Interactivity;
using PostFree.Plugins;

namespace PostFree.Plugins.Sample;

public sealed partial class SamplePane : UserControl
{
    readonly IPluginContext? _context;

    /// <summary>For the XAML previewer.</summary>
    public SamplePane() => InitializeComponent();

    public SamplePane(IPluginContext context, SampleSettings settings) : this() => (_context, DataContext) = (context, settings);

    async void OpenTab_Click(object? sender, RoutedEventArgs e)
    {
        if (_context is { } context) await context.Host.OpenDocumentAsync("tab", "Opened from the sample pane.", CancellationToken.None);
    }
}
