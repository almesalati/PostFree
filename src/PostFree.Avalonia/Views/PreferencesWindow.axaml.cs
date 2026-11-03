using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using FluentAvalonia.UI.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Modeless Preferences window for <see cref="ViewModels.PreferencesViewModel"/>. The code-behind maps the left rail to the page with
/// the same Tag.
/// </summary>
public partial class PreferencesWindow : ToolWindow
{
    /// <summary>0 → "Default", else "13 px".</summary>
    public static readonly IValueConverter FontSizeLabel =
        new FuncValueConverter<double, string>(size => size == 0 ? "Default" : size.ToString(CultureInfo.InvariantCulture) + " px");

    /// <summary>"Default", "1.1" → "HTTP/1.1".</summary>
    public static readonly IValueConverter HttpVersionLabel = new FuncValueConverter<string, string>(v => v == "Default" ? "Default" : "HTTP/" + v);

    public PreferencesWindow()
    {
        InitializeComponent();
        // The SQL page's grid listens to the app-wide options object: let go of it, or the closed window stays alive with it.
        Closed += (_, _) => SqlOptionsGrid.DataContext = null;
        Nav.SelectedItem = Nav.MenuItems[0];
        Nav.SelectionChanged += (_, e) =>
        {
            if (e.SelectedItem is not FANavigationViewItem { Tag: string tag }) return;
            foreach (var page in Pages.Children) page.IsVisible = Equals(page.Tag, tag);
        };
        // The view-model outlives the window (one per app): subscribe while open only.
        Opened += (_, _) => { if (DataContext is PreferencesViewModel vm) vm.Imported += OnImported; };
        Closed += (_, _) => { if (DataContext is PreferencesViewModel vm) vm.Imported -= OnImported; };
    }

    /// <summary>An import replaced the key overrides too: a fresh Keyboard view-model reads them.</summary>
    void OnImported() => KeyboardPage.DataContext = new KeyboardPreferencesViewModel();
}
