using System.Globalization;
using Avalonia.Data.Converters;

namespace PostFree.Desktop.Views;

// Inline validation hints for the secondary windows: "" when the input is valid, else what is missing.
// NOTE: these repeat the view-models' rules (ServerSignInViewModel.CanSubmit, MonitorsViewModel.Save); a shared
// ValidationMessage property on those view-models would let both apps bind it instead.

/// <summary>[ServerUrl, Email, Password] → what the sign-in form still needs.</summary>
public sealed class SignInHintConverter : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) => values switch
    {
        [string url, _, _] when !Uri.TryCreate(url, UriKind.Absolute, out _) => "Enter the server address, for example http://localhost:8080.",
        [_, string email, _] when !email.Contains('@') => "Enter your email address.",
        [_, _, string { Length: 0 }] => "Enter your password.",
        _ => "",
    };
}

/// <summary>[EditName, EditCollection, EditInterval] → what the monitor editor still needs.</summary>
public sealed class MonitorHintConverter : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) => values switch
    {
        [string name, _, _] when name.Trim().Length == 0 => "Name is required.",
        [_, null, _] => "Pick a collection.",
        [_, _, int interval] when interval < 1 => "Interval must be at least 1 minute.",
        _ => "",
    };
}
