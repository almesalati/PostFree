using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Documents;

namespace PostFree.Desktop.Converters;

/// <summary>Row indent in pixels (view-model <c>Indent</c>) → a left margin.</summary>
public sealed class LeftMarginConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => new Thickness(value is double d ? d : 0, 0, 0, 0);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not Visibility.Visible;
}

/// <summary>Null (or empty string) → Collapsed. ConverterParameter "invert" flips it.</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var empty = value is null || value is string { Length: 0 };
        if (parameter as string == "invert") empty = !empty;
        return empty ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Visible when value.ToString() equals one of the '|'-separated names in ConverterParameter.</summary>
public sealed class EqualsToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (parameter as string ?? "").Split('|').Contains(value?.ToString()) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>True when value.ToString() equals one of the '|'-separated names in ConverterParameter.</summary>
public sealed class EqualsToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (parameter as string ?? "").Split('|').Contains(value?.ToString());

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// Foreground as a resource reference (like <c>{DynamicResource}</c>) whose key comes from a binding, so it follows theme switches:
/// <c>conv:ThemeBrush.Foreground="{Binding Status, Converter={StaticResource StatusBrush}}"</c>. A converter that returned the
/// brush itself would keep the old theme's brush on rows already shown.
/// </summary>
public static class ThemeBrush
{
    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.RegisterAttached(
        "Foreground", typeof(string), typeof(ThemeBrush), new PropertyMetadata(null, OnForegroundChanged));

    public static string? GetForeground(DependencyObject d) => (string?)d.GetValue(ForegroundProperty);
    public static void SetForeground(DependencyObject d, string? value) => d.SetValue(ForegroundProperty, value);

    // TextBlock.Foreground and Control.Foreground are both TextElement.Foreground.
    static void OnForegroundChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        if (e.NewValue is string { Length: > 0 } key) element.SetResourceReference(TextElement.ForegroundProperty, key);
        else element.ClearValue(TextElement.ForegroundProperty);
    }
}

/// <summary>Method / kind badge ("GET", "WS", "GQL", "gRPC") → palette brush key (Themes/Colors.*.xaml), for <see cref="ThemeBrush"/>.</summary>
public sealed class MethodBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value?.ToString() ?? "").ToUpperInvariant() switch
        {
            "GET" => "MethodGetBrush",
            "POST" => "MethodPostBrush",
            "PUT" => "MethodPutBrush",
            "PATCH" => "MethodPatchBrush",
            "DEL" or "DELETE" => "MethodDeleteBrush",
            "WS" => "MethodWsBrush",
            "GQL" => "MethodGqlBrush",
            "GRPC" => "MethodGrpcBrush",
            _ => "MethodOtherBrush",
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>HTTP status code → WPF-UI brush key (0 = transport error), for <see cref="ThemeBrush"/>.</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int code ? code switch
        {
            >= 200 and < 300 => "SystemFillColorSuccessBrush",
            >= 300 and < 400 => "SystemFillColorAttentionBrush",
            >= 400 and < 500 => "SystemFillColorCautionBrush",
            _ => "SystemFillColorCriticalBrush",
        } : "TextFillColorSecondaryBrush";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
