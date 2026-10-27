using System.Globalization;
using Avalonia.Data.Converters;

namespace PostFree.Desktop.Views;

public partial class CookieManagerWindow : ToolWindow
{
    public CookieManagerWindow() => InitializeComponent();

    /// <summary>A session cookie has no expiry (Cookie.Expires is DateTime.MinValue): "Session" instead of 1/1/0001.</summary>
    public static readonly IValueConverter ExpiresText =
        new FuncValueConverter<DateTime, string>(d => d == DateTime.MinValue ? "Session" : d.ToString("g", CultureInfo.CurrentCulture));
}
