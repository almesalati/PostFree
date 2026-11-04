using Avalonia.Controls;

namespace PostFree.Desktop.Views;

/// <summary>The playbook builder tab.</summary>
public partial class PlaybookView : UserControl
{
    public PlaybookView()
    {
        YamlSyntax.Register();
        InitializeComponent();
    }
}
