using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Breadcrumb over a <see cref="RequestTabViewModel"/>: parent segments, inline rename, description.</summary>
public partial class RequestBreadcrumb : UserControl
{
    public RequestBreadcrumb() => InitializeComponent();

    void Name_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Commit();
        else if (e.Key == Key.Escape) Revert();
        else return;
        // Leave the box (as WPF's Keyboard.ClearFocus): focus goes to the view around it.
        TopLevel.GetTopLevel(this)?.Focus();
        e.Handled = true;
    }

    void Name_LostFocus(object? sender, RoutedEventArgs e) => Commit();

    void Commit()
    {
        if (DataContext is not RequestTabViewModel vm) return;
        vm.Rename(NameBox.Text ?? "");
        Revert(); // rejected (blank) names snap back
    }

    /// <summary>Shows the tab's title again; SetCurrentValue keeps the OneWay binding.</summary>
    void Revert()
    {
        if (DataContext is RequestTabViewModel vm) NameBox.SetCurrentValue(TextBox.TextProperty, vm.Title);
    }
}
