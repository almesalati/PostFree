using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data.Converters;
using PostFree.Core.Model;
using PostFree.Core.Sql;

namespace PostFree.Desktop.Converters;

// WPF's Visibility converters become bool converters for IsVisible (BoolToVis/InverseBoolToVis are {Binding X} / {Binding !X}).

/// <summary>Row indent in pixels (view-model <c>Indent</c>) → a left margin.</summary>
public sealed class LeftMarginConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => new Thickness(value is double d ? d : 0, 0, 0, 0);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Null (or empty string) → false. ConverterParameter "invert" flips it. Replaces WPF's NullToVis.</summary>
public sealed class NullToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var empty = value is null || value is string { Length: 0 };
        if (parameter as string == "invert") empty = !empty;
        return !empty;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>An enum value's name as people write it (Json → JSON), for pickers bound to the values themselves.</summary>
public sealed class EnumLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        BodyMode.Json => "JSON",
        BodyMode.FormUrlEncoded => "Form (URL-encoded)",
        BodyMode.FormData => "Form data",
        AuthType.Bearer => "Bearer token",
        AuthType.ApiKey => "API key",
        AuthType.Ntlm => "NTLM",
        AuthType.OAuth2 => "OAuth 2.0",
        DbEngine.Postgres => "PostgreSQL",
        DbEngine.Sqlite => "SQLite",
        _ => value?.ToString() ?? "",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A count and its noun (ConverterParameter, singular): 1 error, 2 errors.</summary>
public sealed class PluralConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int n ? (n == 1 ? $"1 {parameter}" : $"{n} {parameter}s") : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>True when value.ToString() equals one of the '|'-separated names in ConverterParameter. Replaces WPF's EqualsToVis too.</summary>
public sealed class EqualsToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (parameter as string ?? "").Split('|').Contains(value?.ToString());

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// Foreground as a resource reference whose key comes from a binding, so it follows theme switches:
/// <c>conv:ThemeBrush.Foreground="{Binding Status, Converter={StaticResource StatusBrush}}"</c>.
/// </summary>
public sealed class ThemeBrush : AvaloniaObject
{
    public static readonly AttachedProperty<string?> ForegroundProperty =
        AvaloniaProperty.RegisterAttached<ThemeBrush, Control, string?>("Foreground");

    static readonly AttachedProperty<IDisposable?> BindingProperty =
        AvaloniaProperty.RegisterAttached<ThemeBrush, Control, IDisposable?>("Binding");

    public static string? GetForeground(Control c) => c.GetValue(ForegroundProperty);
    public static void SetForeground(Control c, string? value) => c.SetValue(ForegroundProperty, value);

    static ThemeBrush() => ForegroundProperty.Changed.AddClassHandler<Control>((c, e) =>
    {
        c.GetValue(BindingProperty)?.Dispose();
        // TextBlock.Foreground and TemplatedControl.Foreground are both TextElement.Foreground.
        if (e.NewValue is string { Length: > 0 } key)
            c.SetValue(BindingProperty, c.Bind(TextElement.ForegroundProperty, c.GetResourceObservable(key)));
        else
        {
            c.ClearValue(BindingProperty);
            c.ClearValue(TextElement.ForegroundProperty);
        }
    });
}

/// <summary>Method / kind badge ("GET", "WS", "GQL", "gRPC") → palette brush key (Themes/Colors.axaml), for <see cref="ThemeBrush"/>.</summary>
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
            "WS" or "SSE" or "SIO" or "MQTT" => "MethodWsBrush", // the realtime kinds share a color
            "GQL" => "MethodGqlBrush",
            "GRPC" => "MethodGrpcBrush",
            _ => "MethodOtherBrush",
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>HTTP status code → WinUI brush key (0 = transport error), for <see cref="ThemeBrush"/>.</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int code ? Key(code) : "TextFillColorSecondaryBrush";

    public static string Key(int code) => code switch
    {
        >= 200 and < 300 => "SystemFillColorSuccessBrush",
        >= 300 and < 400 => "SystemFillColorAttentionBrush",
        >= 400 and < 500 => "SystemFillColorCautionBrush",
        _ => "SystemFillColorCriticalBrush",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
