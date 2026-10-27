using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.LogicalTree;
using Avalonia.Metadata;
using Avalonia.Threading;

namespace PostFree.Desktop.Views;

/// <summary>
/// Builds its content from <see cref="Template"/> the first time it is shown, then keeps it: content of an unselected sub-tab or
/// a hidden body mode is never created until it's needed, and switching back to it stays instant. The content is created in
/// its own dispatcher step below input priority, so the surrounding view renders first and stays responsive.
/// The content inherits the DataContext; elements named inside the template are found with <see cref="Find{T}"/>.
/// </summary>
public sealed class LazyContent : Decorator
{
    bool _queued;

    [Content]
    public IDataTemplate? Template { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is null && Template is not null && !_queued)
        {
            _queued = true;
            Dispatcher.UIThread.Post(Create, DispatcherPriority.Background);
        }
        return base.MeasureOverride(availableSize);
    }

    /// <summary>Only if still shown: a hidden LazyContent isn't measured, and measures again (and creates) once shown.</summary>
    void Create()
    {
        _queued = false;
        if (Child is not null || Template is null || !IsEffectivelyVisible) return;
        Child = Template.Build(DataContext);
    }

    /// <summary>The element named <paramref name="name"/> in the created content of any LazyContent under <paramref name="root"/> (null while not created).</summary>
    public static T? Find<T>(ILogical root, string name) where T : Control =>
        root.GetLogicalDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);
}
