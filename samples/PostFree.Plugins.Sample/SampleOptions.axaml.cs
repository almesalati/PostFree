using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PostFree.Plugins.Sample;

public sealed partial class SampleOptions : UserControl
{
    public SampleOptions() => InitializeComponent();

    async void Save_Click(object? sender, RoutedEventArgs e)
    {
        // Click handlers run on the UI thread, so do file work asynchronously. An exception here reaches the user as a message on this plugin.
        if (DataContext is SampleSettings settings) await settings.SaveAsync();
    }
}
