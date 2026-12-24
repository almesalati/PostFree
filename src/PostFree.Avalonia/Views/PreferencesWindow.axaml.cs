using System.ComponentModel;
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
        AddPluginEntries();
        Nav.SelectionChanged += (_, e) =>
        {
            if (e.SelectedItem is not FANavigationViewItem { Tag: string tag }) return;
            ShowPluginPage(tag);
            foreach (var page in Pages.Children) page.IsVisible = Equals(page.Tag, tag);
        };
        // The view-model outlives the window (one per app): subscribe while open only.
        Opened += (_, _) =>
        {
            if (DataContext is not PreferencesViewModel vm) return;
            vm.Imported += OnImported;
            vm.PropertyChanged += OnChanged;
            ShowRequestedPage(vm);
        };
        Closed += (_, _) =>
        {
            if (DataContext is not PreferencesViewModel vm) return;
            vm.Imported -= OnImported;
            vm.PropertyChanged -= OnChanged;
        };
    }

    void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PreferencesViewModel.Page)) ShowRequestedPage((PreferencesViewModel)sender!);
    }

    void ShowRequestedPage(PreferencesViewModel vm)
    {
        if (vm.Page is not { } page) return;
        vm.Page = null;
        if (Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<FANavigationViewItem>().FirstOrDefault(i => Equals(i.Tag, page)) is { } item) Nav.SelectedItem = item;
    }

    // ---- Plugins: one entry per plugin, from its manifest; its pages are built the first time the entry is selected ----

    static string PluginTag(string pluginId) => PluginService.ContributionPrefix + pluginId;

    void AddPluginEntries()
    {
        if (PluginService.Current is not { } service) return;
        foreach (var plugin in service.Active.Where(p => p.Manifest!.Contributions.OptionsPages.Count > 0).OrderBy(p => p.Manifest!.Name, StringComparer.CurrentCultureIgnoreCase))
            Nav.MenuItems.Add(new FANavigationViewItem { Content = plugin.Manifest!.Name, Tag = PluginTag(plugin.Id), IconSource = new FASymbolIconSource { Symbol = FASymbol.AllApps } });
    }

    void ShowPluginPage(string tag)
    {
        if (!tag.StartsWith(PluginService.ContributionPrefix, StringComparison.Ordinal) || Pages.Children.Any(p => Equals(p.Tag, tag)) || PluginService.Current is not { } service) return;
        var id = tag[PluginService.ContributionPrefix.Length..];
        var pages = service.ManifestOf(id)?.Contributions.OptionsPages ?? [];
        var column = new StackPanel();
        foreach (var page in pages)
        {
            column.Children.Add(new TextBlock { Text = page.Title, Theme = AppThemes.Get("SettingsSectionTheme") });
            column.Children.Add(new PluginViewHost(id, $"Preferences page '{page.Id}'", a => a.OptionsPages.GetValueOrDefault(page.Id)));
        }
        var scroll = new ScrollViewer { Tag = tag, Content = column, IsVisible = false };
        scroll.Classes.Add("prefsPage");
        Pages.Children.Add(scroll);
    }

    /// <summary>An import replaced the key overrides too: a fresh Keyboard view-model reads them.</summary>
    void OnImported() => KeyboardPage.DataContext = new KeyboardPreferencesViewModel();
}
