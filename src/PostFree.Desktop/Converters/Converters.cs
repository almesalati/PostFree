using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace PostFree.Desktop.Converters;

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

/// <summary>Method / kind badge ("GET", "WS", "GQL", "gRPC") → badge color from the active palette (Themes/Colors.*.xaml).</summary>
// NOTE: resolved when the binding updates; prefer the MethodBadge style where a live theme switch matters.
public sealed class MethodBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = (value?.ToString() ?? "").ToUpperInvariant() switch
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
        return Application.Current.TryFindResource(key) ?? System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>HTTP status code → color (0 = transport error).</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value is int code ? code switch
        {
            >= 200 and < 300 => "SystemFillColorSuccessBrush",
            >= 300 and < 400 => "SystemFillColorAttentionBrush",
            >= 400 and < 500 => "SystemFillColorCautionBrush",
            _ => "SystemFillColorCriticalBrush",
        } : "TextFillColorSecondaryBrush";
        return Application.Current.TryFindResource(key) ?? System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
