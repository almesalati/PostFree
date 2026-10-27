using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using ICSharpCode.AvalonEdit.Highlighting;
using Wpf.Ui.Appearance;

namespace PostFree.Desktop.Themes;

/// <summary>Control and row sizes: Compact (~28px, 13px text) or Comfortable (WPF-UI's 32-36px, 14px text).</summary>
public enum Density { Compact, Comfortable }

/// <summary>
/// Keeps the app palette (Colors.Light/Dark.xaml) and AvalonEdit syntax colors in step with the WPF-UI theme,
/// swaps the density dictionary (Density.Compact/Comfortable.xaml), and sets crisp-rendering defaults for every window.
/// </summary>
public static class ThemeResources
{
    const string PaletteFolder = "Themes/Colors.";
    const string DensityFolder = "Themes/Density.";
    static bool _initialized;
    static AppSettings? _settings;

    /// <summary>Raised after the palette and syntax colors changed; open editors redraw.</summary>
    public static event Action? Changed;

    /// <summary>WPF binds to static properties through this event: <c>{Binding (themes:ThemeResources.Density)}</c>.</summary>
    public static event EventHandler<PropertyChangedEventArgs>? StaticPropertyChanged;

    /// <summary>The active density (persisted in <see cref="AppSettings.Density"/>).</summary>
    public static Density Density { get; private set; } = Density.Compact;

    /// <summary>
    /// Settings menu: <c>Command="{x:Static themes:ThemeResources.SetDensityCommand}" CommandParameter="{x:Static themes:Density.Comfortable}"</c>.
    /// </summary>
    public static IRelayCommand<Density> SetDensityCommand { get; } = new RelayCommand<Density>(SetDensity);

    /// <summary>Call once before the first window is created.</summary>
    public static void Initialize(AppSettings? settings = null)
    {
        if (_initialized) return;
        _initialized = true;
        _settings = settings;
        FrameworkElement.UseLayoutRoundingProperty.OverrideMetadata(typeof(Window), new FrameworkPropertyMetadata(true));
        TextOptions.TextFormattingModeProperty.OverrideMetadata(typeof(Window),
            new FrameworkPropertyMetadata(TextFormattingMode.Display, FrameworkPropertyMetadataOptions.Inherits));
        // Window text follows the density: TextBlocks inherit it, WPF-UI controls read the same key.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
            ((Window)s).SetResourceReference(Control.FontSizeProperty, "ControlContentThemeFontSize")));
        ApplyDensity(settings?.Density ?? Density.Compact);
        SwapPalette(ApplicationThemeManager.GetAppTheme());
        ApplicationThemeManager.Changed += (theme, _) => Apply(theme);
        // Syntax colors need every AvalonEdit highlighting definition loaded (tens of ms): that runs on the pool, the recolor here.
        var dispatcher = Dispatcher.CurrentDispatcher;
        Task.Run(() =>
        {
            foreach (var definition in HighlightingManager.Instance.HighlightingDefinitions) _ = definition.NamedHighlightingColors.Count();
        }).ContinueWith(_ => dispatcher.InvokeAsync(() => Apply(ApplicationThemeManager.GetAppTheme())), TaskScheduler.Default);
    }

    /// <summary>Switches density live (open windows re-layout) and saves it.</summary>
    public static void SetDensity(Density density)
    {
        ApplyDensity(density);
        if (_settings is null || _settings.Density == density) return;
        _settings.Density = density;
        _settings.Save();
    }

    static void ApplyDensity(Density density)
    {
        Swap(DensityFolder, density.ToString());
        Density = density;
        StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(nameof(Density)));
    }

    public static void Apply(ApplicationTheme theme)
    {
        if (SwapPalette(theme) is not { } palette) return;
        ApplySyntaxColors(palette);
        Changed?.Invoke();
    }

    // NOTE: high contrast uses the dark palette; WPF-UI's own brushes carry the high-contrast system colors.
    static ResourceDictionary? SwapPalette(ApplicationTheme theme) => Swap(PaletteFolder, theme == ApplicationTheme.Light ? "Light" : "Dark");

    /// <summary>
    /// Replaces the merged dictionary whose Source contains <paramref name="folder"/> (or appends it). Already the right one
    /// (App.xaml's defaults at startup): kept, since a replacement re-styles every element that uses it.
    /// </summary>
    static ResourceDictionary? Swap(string folder, string name)
    {
        if (Application.Current is not { } app) return null;
        var merged = app.Resources.MergedDictionaries;
        var index = merged.ToList().FindIndex(d => d.Source?.OriginalString.Contains(folder, StringComparison.Ordinal) == true);
        if (index >= 0 && merged[index].Source.OriginalString.EndsWith($"{folder}{name}.xaml", StringComparison.Ordinal)) return merged[index];
        var dictionary = new ResourceDictionary { Source = new Uri($"pack://application:,,,/PostFree.Desktop;component/{folder}{name}.xaml") };
        if (index >= 0) merged[index] = dictionary; else merged.Add(dictionary);
        return dictionary;
    }

    /// <summary>Recolors the built-in AvalonEdit definitions in place by mapping each named color to a palette role.</summary>
    static void ApplySyntaxColors(ResourceDictionary palette)
    {
        foreach (var definition in HighlightingManager.Instance.HighlightingDefinitions)
            foreach (var color in definition.NamedHighlightingColors)
            {
                if (color.IsFrozen) continue;
                color.Foreground = Role(color.Name) is { } role && palette[role] is Color c ? new SimpleHighlightingBrush(c) : null;
                color.Background = null;
            }
    }

    // Order matters: "AttributeValue" is a string, "AttributeName" an attribute; "JavaScriptKeyWords" a keyword.
    static string? Role(string? name) => name switch
    {
        null => null,
        _ when Has(name, "Comment") => "SyntaxComment",
        _ when Has(name, "String") || Has(name, "Char") || Has(name, "AttributeValue") || Has(name, "CData") || Has(name, "Regex") => "SyntaxString",
        _ when Has(name, "Digit") || Has(name, "Number") => "SyntaxNumber",
        _ when Has(name, "Bool") || Has(name, "Null") || Has(name, "Literal") || Has(name, "Keyword") => "SyntaxKeyword",
        _ when Has(name, "FieldName") || Has(name, "Property") => "SyntaxProperty",
        _ when Has(name, "Attribute") => "SyntaxAttribute",
        _ when Has(name, "Tag") || Has(name, "DocType") || Has(name, "Declaration") => "SyntaxTag",
        _ when Has(name, "Entity") => "SyntaxEntity",
        _ when Has(name, "Function") || Has(name, "Intrinsic") || Has(name, "Global") => "SyntaxFunction",
        _ when Has(name, "Punctuation") || Has(name, "Slash") || Has(name, "Assignment") => "SyntaxPunctuation",
        _ => null,
    };

    static bool Has(string name, string part) => name.Contains(part, StringComparison.OrdinalIgnoreCase);
}
