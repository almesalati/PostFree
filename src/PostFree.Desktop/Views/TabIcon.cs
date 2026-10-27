using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.Views;

/// <summary>
/// <c>views:TabIcon.Symbol="Options24"</c> on a TabItem puts a Fluent icon before its header text.
/// Works for text and bound headers (via a HeaderTemplate); element headers add the icon inline instead,
/// because WPF ignores HeaderTemplate when Header is already a UIElement.
/// </summary>
public static class TabIcon
{
    public static readonly DependencyProperty SymbolProperty = DependencyProperty.RegisterAttached(
        "Symbol", typeof(SymbolRegular), typeof(TabIcon), new PropertyMetadata(SymbolRegular.Empty, OnSymbolChanged));

    public static SymbolRegular GetSymbol(DependencyObject d) => (SymbolRegular)d.GetValue(SymbolProperty);
    public static void SetSymbol(DependencyObject d, SymbolRegular value) => d.SetValue(SymbolProperty, value);

    static readonly Dictionary<SymbolRegular, DataTemplate> Templates = [];

    static void OnSymbolChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TabItem tab) tab.HeaderTemplate = For((SymbolRegular)e.NewValue);
    }

    /// <summary>One sealed template per symbol (icon, then the header content), shared by every tab using it.</summary>
    static DataTemplate For(SymbolRegular symbol)
    {
        if (Templates.TryGetValue(symbol, out var cached)) return cached;
        var icon = new FrameworkElementFactory(typeof(SymbolIcon));
        icon.SetValue(SymbolIcon.SymbolProperty, symbol);
        icon.SetValue(Control.FontSizeProperty, 14.0);
        icon.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        icon.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetBinding(ContentPresenter.ContentProperty, new Binding());
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        panel.AppendChild(icon);
        panel.AppendChild(content);
        var template = new DataTemplate { VisualTree = panel };
        template.Seal();
        return Templates[symbol] = template;
    }
}
