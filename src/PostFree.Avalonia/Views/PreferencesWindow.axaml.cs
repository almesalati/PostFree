using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Modeless Preferences window for <see cref="ViewModels.PreferencesViewModel"/>. The code-behind maps the left rail to the page with
/// the same Tag and fills the font pickers with the installed fonts (listed on the pool).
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
        Nav.SelectedItem = Nav.MenuItems[0];
        Nav.SelectionChanged += (_, e) =>
        {
            if (e.SelectedItem is not FANavigationViewItem { Tag: string tag }) return;
            foreach (var page in Pages.Children) page.IsVisible = Equals(page.Tag, tag);
        };
        // The view-model outlives the window (one per app): subscribe while open only.
        Opened += (_, _) => { if (DataContext is PreferencesViewModel vm) vm.Imported += OnImported; };
        Closed += (_, _) => { if (DataContext is PreferencesViewModel vm) vm.Imported -= OnImported; };
        Opened += async (_, _) =>
        {
            string[] fonts;
            try { fonts = await Task.Run(() => FontManager.Current.SystemFonts.Select(f => f.Name).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToArray()); }
            catch (InvalidOperationException) { return; } // no font manager (headless): the boxes still take a typed name
            InterfaceFontBox.ItemsSource = fonts;
            EditorFontBox.ItemsSource = fonts;
        };
    }

    /// <summary>An import replaced the key overrides too: a fresh Keyboard view-model reads them.</summary>
    void OnImported() => KeyboardPage.DataContext = new KeyboardPreferencesViewModel();
}
