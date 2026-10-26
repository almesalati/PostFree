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

/// <summary>Method / kind badge ("GET", "WS", "GQL", "gRPC") → badge color.</summary>
public sealed class MethodBrushConverter : IValueConverter
{
    static readonly Dictionary<string, SolidColorBrush> Brushes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GET"] = Make(0x2E, 0xA0, 0x43),
        ["POST"] = Make(0xE0, 0x8A, 0x00),
        ["PUT"] = Make(0x2F, 0x7F, 0xD8),
        ["PATCH"] = Make(0x9B, 0x59, 0xB6),
        ["DEL"] = Make(0xD9, 0x3F, 0x3F),
        ["DELETE"] = Make(0xD9, 0x3F, 0x3F),
        ["WS"] = Make(0x00, 0x9E, 0x9E),
        ["GQL"] = Make(0xE1, 0x00, 0x98),
        ["gRPC"] = Make(0x24, 0x6E, 0xB9),
    };

    static readonly SolidColorBrush Other = Make(0x80, 0x80, 0x80);

    static SolidColorBrush Make(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Brushes.GetValueOrDefault(value?.ToString() ?? "", Other);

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
            >= 300 and < 400 => "AccentTextFillColorPrimaryBrush",
            >= 400 and < 500 => "SystemFillColorCautionBrush",
            _ => "SystemFillColorCriticalBrush",
        } : "TextFillColorSecondaryBrush";
        return Application.Current.TryFindResource(key) ?? System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
