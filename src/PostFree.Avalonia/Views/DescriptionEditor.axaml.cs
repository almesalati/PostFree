using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Markdown editor for a <see cref="KeyValueViewModel"/>'s description (DataContext). It opens on the rendered page when there's a
/// description to read and on the source when there's none; the page is drawn only while shown, so typing never lays one out.
/// </summary>
public partial class DescriptionEditor : UserControl
{
    public DescriptionEditor()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            PreviewToggle.IsChecked = !string.IsNullOrEmpty((DataContext as KeyValueViewModel)?.Description);
            ShowMode();
        };
    }

    void Preview_Changed(object? sender, RoutedEventArgs e) => ShowMode();

    void ShowMode()
    {
        var preview = PreviewToggle.IsChecked == true;
        Source.IsVisible = !preview;
        PreviewScroller.IsVisible = preview;
        Markdown.SetSource(Preview, preview ? (DataContext as KeyValueViewModel)?.Description : null);
        if (!preview)
            Dispatcher.UIThread.Post(() =>
            {
                Source.Focus();
                Source.CaretIndex = Source.Text?.Length ?? 0;
            }, DispatcherPriority.Input);
    }
}
