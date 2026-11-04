using Avalonia.Controls;

namespace PostFree.Desktop.Views;

/// <summary>The role editor tab.</summary>
public partial class RoleView : UserControl
{
    public RoleView()
    {
        YamlSyntax.Register();
        InitializeComponent();
    }
}
