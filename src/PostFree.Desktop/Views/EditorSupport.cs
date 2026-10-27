using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A variable visible to a tab, with the scope it resolves from (narrowest wins).</summary>
public sealed record VariableEntry(string Name, string? Value, string Scope);

/// <summary>Variables in scope for the tab hosting an element; "Insert variable ▸" menus.</summary>
public static class VariableMenu
{
    public static readonly string[] DynamicNames = ["$guid", "$randomUUID", "$timestamp", "$isoTimestamp", "$randomInt"];

    /// <summary>The tab view-model in <paramref name="element"/>'s DataContext chain (context menus: their placement target's).</summary>
    public static TabViewModel? FindTab(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is FrameworkElement { DataContext: TabViewModel tab }) return tab;
            d = d switch
            {
                ContextMenu menu => menu.PlacementTarget,
                Visual => VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d),
                _ => LogicalTreeHelper.GetParent(d),
            };
        }
        return null;
    }

    /// <summary>The variable context a tab resolves with (globals + active environment for non-item tabs).</summary>
    public static VariableContext Context(TabViewModel tab)
    {
        if (tab.Item is TreeItem item) return tab.Owner.CreateVariableContext(item);
        var ctx = new VariableContext();
        foreach (var kv in tab.Owner.Workspace.Info.Globals.Where(k => k.Enabled)) ctx.Globals[kv.Key] = kv.Value;
        if (tab.Owner.ActiveEnvironment is { } env)
        {
            foreach (var v in env.Variables.Where(v => v.Enabled)) ctx.Environment[v.Key] = v.Value;
            foreach (var (k, v) in tab.Owner.State.CurrentValues(env.Id)) ctx.Environment[k] = v;
        }
        return ctx;
    }

    /// <summary>Scope label and value of <paramref name="name"/>, or null when it doesn't resolve.</summary>
    public static VariableEntry? Lookup(VariableContext ctx, string name, string? environmentName)
    {
        if (DynamicNames.Contains(name)) return new(name, null, "Dynamic");
        if (ctx.Local.TryGetValue(name, out var v)) return new(name, v, "Local");
        if (ctx.Data.TryGetValue(name, out v)) return new(name, v, "Data");
        if (ctx.Environment.TryGetValue(name, out v)) return new(name, v, environmentName is null ? "Environment" : $"Environment · {environmentName}");
        if (ctx.Collection.TryGetValue(name, out v)) return new(name, v, "Collection");
        return ctx.Globals.TryGetValue(name, out v) ? new(name, v, "Globals") : null;
    }

    public static List<VariableEntry> All(TabViewModel tab)
    {
        var ctx = Context(tab);
        var env = tab.Owner.ActiveEnvironment?.Name;
        return [.. ctx.Local.Keys.Concat(ctx.Data.Keys).Concat(ctx.Environment.Keys).Concat(ctx.Collection.Keys).Concat(ctx.Globals.Keys)
            .Distinct().Order(StringComparer.OrdinalIgnoreCase).Select(n => Lookup(ctx, n, env)!)
            .Concat(DynamicNames.Select(n => new VariableEntry(n, null, "Dynamic")))];
    }

    /// <summary>"Insert variable ▸" with one item per variable; <paramref name="insert"/> gets "{{name}}".</summary>
    public static MenuItem Build(DependencyObject owner, Action<string> insert)
    {
        var root = new MenuItem { Header = "Insert variable" };
        var vars = FindTab(owner) is { } tab ? All(tab) : DynamicNames.Select(n => new VariableEntry(n, null, "Dynamic")).ToList();
        foreach (var group in vars.GroupBy(v => v.Scope))
        {
            if (root.Items.Count > 0) root.Items.Add(new Separator());
            foreach (var v in group)
            {
                var item = new MenuItem
                {
                    Header = v.Name,
                    InputGestureText = group.Key,
                    ToolTip = v.Value is null ? null : Truncate(v.Value, 120),
                };
                item.Click += (_, _) => insert("{{" + v.Name + "}}");
                root.Items.Add(item);
            }
        }
        return root;
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>Replaces the selection in <paramref name="box"/> with <paramref name="text"/> and puts the caret after it.</summary>
    public static void InsertInto(TextBox box, string text)
    {
        var at = box.SelectionStart;
        box.SelectedText = text;
        box.CaretIndex = at + text.Length;
        box.SelectionLength = 0;
        box.Focus();
    }
}

/// <summary>Common HTTP header names and values for autocomplete.</summary>
public static class HttpHeaders
{
    public static string[] Names { get; } =
    [
        "Accept", "Accept-Charset", "Accept-Encoding", "Accept-Language", "Authorization", "Cache-Control", "Connection",
        "Content-Disposition", "Content-Encoding", "Content-Language", "Content-Length", "Content-Type", "Cookie", "Date", "DNT",
        "Expect", "Forwarded", "From", "Host", "If-Match", "If-Modified-Since", "If-None-Match", "If-Range", "If-Unmodified-Since",
        "Origin", "Pragma", "Prefer", "Range", "Referer", "TE", "Upgrade", "User-Agent", "Via", "X-API-Key", "X-Correlation-ID",
        "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Request-ID", "X-Requested-With",
    ];

    static readonly string[] MediaTypes =
    [
        "application/json", "application/xml", "application/x-www-form-urlencoded", "multipart/form-data", "text/plain", "text/html",
        "text/xml", "text/csv", "application/octet-stream", "application/graphql", "application/problem+json", "application/ld+json",
        "application/javascript", "application/pdf",
    ];

    public static IReadOnlyList<string>? ValuesFor(string? header) => header?.Trim().ToLowerInvariant() switch
    {
        "content-type" => MediaTypes,
        "accept" => ["*/*", .. MediaTypes],
        "accept-encoding" => ["gzip, deflate, br", "gzip", "deflate", "br", "identity"],
        "cache-control" => ["no-cache", "no-store", "max-age=0", "must-revalidate"],
        "connection" => ["keep-alive", "close"],
        "accept-language" => ["en-US,en;q=0.9", "*"],
        _ => null,
    };

    /// <summary>Binding converter: header name → value suggestions.</summary>
    public static IValueConverter ValuesConverter { get; } = new Converter();

    sealed class Converter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => ValuesFor(value as string);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

/// <summary>
/// <c>views:Suggest.Source="{...}"</c> on a TextBox: a lightweight autocomplete popup (prefix matches first, then substring).
/// Up/Down choose, Enter/Tab accept, Esc closes. One shared popup serves every text box.
/// </summary>
public static class Suggest
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source", typeof(IEnumerable), typeof(Suggest), new PropertyMetadata(null, OnSourceChanged));

    public static IEnumerable? GetSource(DependencyObject d) => (IEnumerable?)d.GetValue(SourceProperty);
    public static void SetSource(DependencyObject d, IEnumerable? value) => d.SetValue(SourceProperty, value);

    static Popup? _popup;
    static ListBox? _list;
    static TextBox? _target;
    static bool _accepting;

    static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box || (e.OldValue is null) == (e.NewValue is null)) return;
        if (e.NewValue is null)
        {
            box.TextChanged -= OnTextChanged;
            box.PreviewKeyDown -= OnKeyDown;
            box.LostKeyboardFocus -= OnLostFocus;
            return;
        }
        box.TextChanged += OnTextChanged;
        box.PreviewKeyDown += OnKeyDown;
        box.LostKeyboardFocus += OnLostFocus;
    }

    static void EnsurePopup()
    {
        if (_popup is not null) return;
        _list = new ListBox { Focusable = false, MaxHeight = 240, MinWidth = 220, BorderThickness = new Thickness(0), Padding = new Thickness(2) };
        _list.SetResourceReference(Control.BackgroundProperty, "ApplicationBackgroundBrush");
        _list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if ((e.OriginalSource as DependencyObject)?.FindAncestor<ListBoxItem>() is { Content: string s }) Accept(s);
        };
        var border = new Border { Child = _list, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(2) };
        border.SetResourceReference(Border.BackgroundProperty, "ApplicationBackgroundBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        _popup = new Popup { Child = border, Placement = PlacementMode.Bottom, StaysOpen = true, AllowsTransparency = true, Focusable = false };
    }

    static void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender;
        if (_accepting || !box.IsKeyboardFocused) return;
        var text = box.Text.Trim();
        var source = GetSource(box)?.Cast<string>() ?? [];
        var matches = text.Length == 0 ? [] : source.Where(s => s.StartsWith(text, StringComparison.OrdinalIgnoreCase))
            .Concat(source.Where(s => !s.StartsWith(text, StringComparison.OrdinalIgnoreCase) && s.Contains(text, StringComparison.OrdinalIgnoreCase)))
            .Where(s => !s.Equals(text, StringComparison.OrdinalIgnoreCase)).Take(10).ToList();
        if (matches.Count == 0)
        {
            Close();
            return;
        }
        EnsurePopup();
        _list!.ItemsSource = matches;
        _list.SelectedIndex = 0;
        _target = box;
        _popup!.PlacementTarget = box;
        _popup.IsOpen = true;
    }

    /// <summary>Shows every suggestion for <paramref name="box"/> (e.g. on Ctrl+Space).</summary>
    public static void ShowAll(TextBox box)
    {
        if (GetSource(box)?.Cast<string>().ToList() is not { Count: > 0 } all) return;
        EnsurePopup();
        _list!.ItemsSource = all;
        _list.SelectedIndex = 0;
        _target = box;
        _popup!.PlacementTarget = box;
        _popup.IsOpen = true;
    }

    static void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ShowAll((TextBox)sender);
            e.Handled = true;
            return;
        }
        if (_popup is not { IsOpen: true } || _target != sender) return;
        switch (e.Key)
        {
            case Key.Down: _list!.SelectedIndex = Math.Min(_list.SelectedIndex + 1, _list.Items.Count - 1); _list.ScrollIntoView(_list.SelectedItem); break;
            case Key.Up: _list!.SelectedIndex = Math.Max(_list.SelectedIndex - 1, 0); _list.ScrollIntoView(_list.SelectedItem); break;
            case Key.Enter or Key.Tab when _list!.SelectedItem is string s: Accept(s); if (e.Key == Key.Tab) return; break;
            case Key.Escape: Close(); break;
            default: return;
        }
        e.Handled = true;
    }

    static void OnLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_target == sender) Close();
    }

    static void Accept(string value)
    {
        if (_target is not { } box) return;
        _accepting = true;
        box.Text = value;
        box.CaretIndex = value.Length;
        _accepting = false;
        Close();
    }

    static void Close()
    {
        if (_popup is not null) _popup.IsOpen = false;
        _target = null;
    }

    public static T? FindAncestor<T>(this DependencyObject? d) where T : DependencyObject
    {
        for (; d is not null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T t) return t;
        return null;
    }
}

/// <summary>Small converters used by the request editor views (referenced with x:Static).</summary>
public static class EditorConverters
{
    /// <summary>CodeTarget → "C# HttpClient" etc.</summary>
    public static IValueConverter CodeTargetName { get; } = new Lambda(v => v is Core.CodeGen.CodeTarget t ? Core.CodeGen.CodeGenerator.DisplayName(t) : v);

    /// <summary>Multi-line text → its first line, truncated (history menus).</summary>
    public static IValueConverter OneLine { get; } = new Lambda(v => v is string s ? VariableMenu.Truncate(s.Split('\n')[0].Trim(), 80) : v);

    /// <summary>true → 2* column/row, false → 0 (collapses a star-sized pane next to a 3* one).</summary>
    public static IValueConverter StarWhenTrue { get; } = new Lambda(v => v is true ? new GridLength(2, GridUnitType.Star) : new GridLength(0));

    sealed class Lambda(Func<object?, object?> convert) : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => convert(value);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

/// <summary><c>views:DropDown.OpensMenu="True"</c>: a left click opens the button's ContextMenu below it.</summary>
public static class DropDown
{
    public static readonly DependencyProperty OpensMenuProperty = DependencyProperty.RegisterAttached(
        "OpensMenu", typeof(bool), typeof(DropDown), new PropertyMetadata(false, (d, e) =>
        {
            if (d is ButtonBase b && e.NewValue is true) b.Click += (_, _) => Open(b);
        }));

    public static bool GetOpensMenu(DependencyObject d) => (bool)d.GetValue(OpensMenuProperty);
    public static void SetOpensMenu(DependencyObject d, bool value) => d.SetValue(OpensMenuProperty, value);

    public static void Open(FrameworkElement owner)
    {
        if (owner.ContextMenu is not { } menu) return;
        menu.PlacementTarget = owner;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
