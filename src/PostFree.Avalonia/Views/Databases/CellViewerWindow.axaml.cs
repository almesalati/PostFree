using System.ComponentModel;
using Avalonia.Media;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The value viewer of a grid cell (<see cref="CellViewerViewModel"/>); decodes an image value off the UI thread.</summary>
public partial class CellViewerWindow : ToolWindow
{
    CellViewerViewModel? _vm;

    public CellViewerWindow() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = DataContext as CellViewerViewModel;
        if (_vm is null) return;
        _vm.PropertyChanged += OnVmChanged;
        _ = ShowImageAsync(_vm.Image);
    }

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CellViewerViewModel.Image)) _ = ShowImageAsync(_vm?.Image);
    }

    async Task ShowImageAsync(byte[]? bytes)
    {
        Preview.Source = null;
        if (bytes is null) return;
        try { Preview.Source = (IImage)(await Task.Run(() => Ui.DecodeImage(bytes))).Image; }
        catch (Exception ex) when (ex is NotSupportedException or FormatException or IOException or ArgumentException) { /* not an image this platform decodes */ }
    }
}
