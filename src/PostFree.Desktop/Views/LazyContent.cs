using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace PostFree.Desktop.Views;

/// <summary>
/// Builds its content from <see cref="Template"/> the first time it is shown, then keeps it: content of an unselected sub-tab or
/// a collapsed body mode is never created until it's needed, and switching back to it stays instant. The content is created in
/// its own dispatcher step below input priority, so the surrounding view renders first and stays responsive.
/// The content inherits the DataContext; elements named inside the template are found with <see cref="Find{T}"/>.
/// </summary>
[ContentProperty(nameof(Template))]
public sealed class LazyContent : Decorator
{
    bool _queued;

    public DataTemplate? Template { get; set; }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is null && Template is not null && !_queued)
        {
            _queued = true;
            Dispatcher.InvokeAsync(Create, DispatcherPriority.Background);
        }
        return base.MeasureOverride(constraint);
    }

    /// <summary>
    /// Only if still shown: a Visibility binding of an element created during layout attaches after the first measure, so a
    /// collapsed LazyContent is measured once as visible. It then waits to be shown and re-measures: an element shown again at
    /// an unchanged size isn't measured again otherwise.
    /// </summary>
    void Create()
    {
        _queued = false;
        if (Child is not null || Template is null) return;
        if (!IsVisible)
        {
            IsVisibleChanged -= OnShown;
            IsVisibleChanged += OnShown;
            return;
        }
        Child = (UIElement)Template.LoadContent();
    }

    void OnShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible) return;
        IsVisibleChanged -= OnShown;
        InvalidateMeasure();
    }

    /// <summary>The element named <paramref name="name"/> in the created content of any LazyContent under <paramref name="root"/> (null while not created).</summary>
    public static T? Find<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found && found.Name == name) return found;
            if (Find<T>(child, name) is { } deeper) return deeper;
        }
        return null;
    }
}
