using Avalonia.Data.Converters;
using FluentIcons.Common;
using PostFree.Core.Network;

namespace PostFree.Desktop.Views;

/// <summary>Check status → icon and its WinUI brush key (for <c>conv:ThemeBrush.Foreground</c>), for the Network tabs.</summary>
public static class NetworkConverters
{
    public static IValueConverter CheckSymbol { get; } = new FuncValueConverter<CheckStatus, Symbol>(s => s switch
    {
        CheckStatus.Pass => Symbol.CheckmarkCircle,
        CheckStatus.Warn => Symbol.Warning,
        CheckStatus.Fail => Symbol.ErrorCircle,
        _ => Symbol.SubtractCircle,
    });

    /// <summary>Device kind → its map colour's brush key (for <c>conv:ThemeBrush.Foreground</c>): the legend matches the map.</summary>
    public static IValueConverter KindBrush { get; } = new FuncValueConverter<DeviceKind, string>(NetworkMapView.KindBrushKey);

    public static IValueConverter CheckBrush { get; } = new FuncValueConverter<CheckStatus, string>(s => s switch
    {
        CheckStatus.Pass => "SystemFillColorSuccessBrush",
        CheckStatus.Warn => "SystemFillColorCautionBrush",
        CheckStatus.Fail => "SystemFillColorCriticalBrush",
        _ => "TextFillColorTertiaryBrush",
    });
}
