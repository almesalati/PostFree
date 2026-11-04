using Avalonia.Controls;

namespace PostFree.Desktop.Views;

/// <summary>The inventory editor tab.</summary>
public partial class InventoryView : UserControl
{
    public InventoryView()
    {
        YamlSyntax.Register();
        InitializeComponent();
    }
}
