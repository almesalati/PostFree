using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Highlighting;
using Wpf.Ui.Appearance;

namespace PostFree.Desktop.Themes;

/// <summary>
/// Keeps the app palette (Colors.Light/Dark.xaml) and AvalonEdit syntax colors in step with the WPF-UI theme,
/// and sets crisp-rendering defaults for every window.
/// </summary>
public static class ThemeResources
{
    const string PaletteFolder = "Themes/Colors.";
    static bool _initialized;

    /// <summary>Raised after the palette and syntax colors changed; open editors redraw.</summary>
    public static event Action? Changed;

    /// <summary>Call once before the first window is created.</summary>
    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        FrameworkElement.UseLayoutRoundingProperty.OverrideMetadata(typeof(Window), new FrameworkPropertyMetadata(true));
        TextOptions.TextFormattingModeProperty.OverrideMetadata(typeof(Window),
            new FrameworkPropertyMetadata(TextFormattingMode.Display, FrameworkPropertyMetadataOptions.Inherits));
        Apply(ApplicationThemeManager.GetAppTheme());
        ApplicationThemeManager.Changed += (theme, _) => Apply(theme);
    }

    public static void Apply(ApplicationTheme theme)
    {
        if (Application.Current is not { } app) return;
        // NOTE: high contrast uses the dark palette; WPF-UI's own brushes carry the high-contrast system colors.
        var name = theme == ApplicationTheme.Light ? "Light" : "Dark";
        var merged = app.Resources.MergedDictionaries;
        var index = merged.ToList().FindIndex(d => d.Source?.OriginalString.Contains(PaletteFolder, StringComparison.Ordinal) == true);
        var palette = new ResourceDictionary { Source = new Uri($"pack://application:,,,/PostFree.Desktop;component/{PaletteFolder}{name}.xaml") };
        if (index >= 0) merged[index] = palette; else merged.Add(palette);
        ApplySyntaxColors(palette);
        Changed?.Invoke();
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
