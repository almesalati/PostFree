using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A result of the Preferences search: a page, or a setting row on it.</summary>
public sealed record SettingHit(string Title, string PageTitle, string Hint, FANavigationViewItem Page, Grid? Row)
{
    /// <summary>Every word of the search is in the label, the description or the page's name.</summary>
    public bool Matches(string search) => search.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
        Title.Contains(word, StringComparison.OrdinalIgnoreCase) || Hint.Contains(word, StringComparison.OrdinalIgnoreCase)
        || Row is not null && PageTitle.Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <summary>What the search box shows for a picked result.</summary>
    public override string ToString() => Title;
}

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
        InitSearch();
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

    // ---- Search ----

    void InitSearch()
    {
        Search.ItemFilter = (text, item) => item is SettingHit hit && hit.Matches(text ?? "");
        Search.GotFocus += (_, _) => Search.ItemsSource ??= Settings(); // read from the pages the first time it is used
        // Arrowing through the list previews each hit; closing the list on one (Enter, click) moves the focus to it.
        Search.SelectionChanged += (_, _) => Reveal(Search.SelectedItem as SettingHit);
        Search.DropDownClosed += (_, _) =>
        {
            if (Search.SelectedItem is not SettingHit hit) return;
            Search.Text = "";
            // After the box is done with the key or click that picked it, which leaves the focus in the box.
            if (hit.Row is { } row) Dispatcher.UIThread.Post(() => row.Children[^1].Focus(NavigationMethod.Tab), DispatcherPriority.Background);
        };
    }

    /// <summary>The pages themselves, then every setting row on them.</summary>
    // NOTE: the SQL grid's options, the keyboard shortcuts and plugin pages are found by page name only (Keyboard has its own search).
    List<SettingHit> Settings()
    {
        var pages = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<FANavigationViewItem>().Select(i => new SettingHit($"{i.Content}", "Page", "", i, null)).ToList();
        return [.. pages, .. from page in pages
                             from row in Pages.Children.Where(p => Equals(p.Tag, page.Page.Tag)).SelectMany(p => p.GetLogicalDescendants()).OfType<Grid>()
                             where row.Classes.Contains("settingRow")
                             let texts = (row.Children[0] is Panel labels ? labels.Children : row.Children).OfType<TextBlock>().Select(t => t.Text).ToList()
                             select new SettingHit(texts[0] ?? "", page.Title, string.Join(' ', texts.Skip(1)), page.Page, row)];
    }

    void Reveal(SettingHit? hit)
    {
        if (hit is null) return;
        Nav.SelectedItem = hit.Page;
        // After the layout that shows the page.
        if (hit.Row is { } row) Dispatcher.UIThread.Post(row.BringIntoView, DispatcherPriority.Background);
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

    /// <summary>An import or a reset replaced the key overrides too: a fresh Keyboard view-model reads them.</summary>
    void OnImported() => KeyboardPage.DataContext = new KeyboardPreferencesViewModel();
}
