using Avalonia.Controls;

namespace PostFree.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        if (OperatingSystem.IsMacOS())
        {
            TitleBarContent.Margin = new(78, 0, 0, 0); // keep the traffic lights' inset free
            MenuBar.IsVisible = false;
        }
    }
}
