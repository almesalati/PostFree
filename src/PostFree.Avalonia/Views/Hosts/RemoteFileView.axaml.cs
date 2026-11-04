using Avalonia.Controls;

namespace PostFree.Desktop.Views;

/// <summary>A remote file in the code editor (<see cref="ViewModels.RemoteFileTabViewModel"/>); Ctrl+S goes through the shell's Save.</summary>
public partial class RemoteFileView : UserControl
{
    public RemoteFileView() => InitializeComponent();
}
