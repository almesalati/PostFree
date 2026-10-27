using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Request / response arrangement shared by every request tab: stacked (response below) or side by side (response right).
/// Stored in <see cref="AppSettings.RequestLayout"/>; views bind <c>{Binding IsSideBySide, Source={x:Static vm:RequestLayout.Current}}</c>.
/// </summary>
// NOTE: one global layout, no per-tab override (the session file that would carry it is outside the request editor).
public sealed partial class RequestLayout : ObservableObject
{
    public const string Stacked = "Stacked", SideBySide = "SideBySide";

    public static RequestLayout Current { get; } = new();

    /// <summary>Ctrl+Alt+L, the request header's layout button and the View menu.</summary>
    public static IRelayCommand ToggleCommand { get; } = new RelayCommand(() => Current.IsSideBySide = !Current.IsSideBySide);

    RequestLayout() => IsSideBySide = Splits.Settings?.RequestLayout == SideBySide;

    [ObservableProperty] public partial bool IsSideBySide { get; set; }

    partial void OnIsSideBySideChanged(bool value)
    {
        _ = Perf.Rendered("request layout toggle → rendered", Perf.Now);
        if (Splits.Settings is { } settings) settings.RequestLayout = value ? SideBySide : Stacked;
    }
}
