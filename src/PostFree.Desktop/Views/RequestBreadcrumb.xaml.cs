using System.Windows.Controls;
using System.Windows.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class RequestBreadcrumb : UserControl
{
    public RequestBreadcrumb() => InitializeComponent();

    void Name_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Commit();
        else if (e.Key == Key.Escape) NameBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        else return;
        Keyboard.ClearFocus();
        e.Handled = true;
    }

    void Name_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => Commit();

    void Commit()
    {
        if (DataContext is not RequestTabViewModel vm) return;
        vm.Rename(NameBox.Text);
        NameBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget(); // rejected (blank) names snap back
    }
}
