using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace PostFree.Desktop.Views;

/// <summary>
/// <c>views:TabIcon.Symbol="Options"</c> on a TabItem puts a Fluent icon before its header text (WPF: <c>"Options24"</c>; the size
/// suffix is dropped). Works for text and bound headers (via a HeaderTemplate); a Control header ignores HeaderTemplate,
/// so element headers add the icon inline instead.
/// </summary>
public static class TabIcon
{
    public static readonly AttachedProperty<Symbol> SymbolProperty =
        AvaloniaProperty.RegisterAttached<TabItem, Symbol>("Symbol", typeof(TabIcon));

    public static Symbol GetSymbol(TabItem tab) => tab.GetValue(SymbolProperty);
    public static void SetSymbol(TabItem tab, Symbol value) => tab.SetValue(SymbolProperty, value);

    static readonly Dictionary<Symbol, IDataTemplate> Templates = [];

    static TabIcon() => SymbolProperty.Changed.AddClassHandler<TabItem>((tab, e) => tab.HeaderTemplate = For(e.GetNewValue<Symbol>()));

    /// <summary>One template per symbol (icon, then the header content), shared by every tab using it.</summary>
    static IDataTemplate For(Symbol symbol)
    {
        if (Templates.TryGetValue(symbol, out var cached)) return cached;
        var template = new FuncDataTemplate<object?>((_, _) =>
        {
            var icon = new SymbolIcon { Symbol = symbol, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            icon.Bind(SymbolIcon.FontSizeProperty, icon.GetResourceObservable("IconSizeSmall"));
            var content = new ContentPresenter { VerticalAlignment = VerticalAlignment.Center };
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, content } };
            // From the panel: a ContentPresenter makes its content its own DataContext, so bound to itself it stays at the first value.
            content.Bind(ContentPresenter.ContentProperty, panel.GetObservable(StyledElement.DataContextProperty));
            return panel;
        }, supportsRecycling: true);
        return Templates[symbol] = template;
    }
}
