using Avalonia.Data.Converters;

namespace PostFree.Desktop.Views;

/// <summary>Brush keys for the response pane, for <c>conv:ThemeBrush.Foreground</c> (so colors follow a theme switch).</summary>
public static class ResponseViewConverters
{
    /// <summary>JSON tree value kind → the editor's syntax brush (ResponseView builds them from the Syntax* palette colors).</summary>
    public static IValueConverter JsonKindBrush { get; } = new FuncValueConverter<string?, string>(kind => kind switch
    {
        "string" => ResponseView.JsonStringBrush,
        "number" => ResponseView.JsonNumberBrush,
        "bool" or "null" => ResponseView.JsonKeywordBrush,
        _ => "TextFillColorSecondaryBrush",
    });

    /// <summary>Console line level → WinUI status brush; plain log lines keep the default text color.</summary>
    public static IValueConverter ConsoleLevelBrush { get; } = new FuncValueConverter<string?, string?>(level => level switch
    {
        "error" => "SystemFillColorCriticalBrush",
        "warn" => "SystemFillColorCautionBrush",
        "info" => "SystemFillColorAttentionBrush",
        _ => null,
    });
}
