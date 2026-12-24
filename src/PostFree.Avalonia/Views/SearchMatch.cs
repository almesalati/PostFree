using Avalonia;
using Avalonia.Controls;

namespace PostFree.Desktop.Views;

/// <summary>
/// <c>views:SearchMatch.Text="{Binding …}"</c> on a list: the search text whose matches its rows tint (inherited, so set once).
/// Drawn by <see cref="VariableHighlight"/> text boxes and <see cref="TreeRowView"/>, for the realized rows only.
/// </summary>
public static class SearchMatch
{
    public static readonly AttachedProperty<string?> TextProperty =
        AvaloniaProperty.RegisterAttached<Control, string?>("Text", typeof(SearchMatch), inherits: true);

    public static string? GetText(Control c) => c.GetValue(TextProperty);
    public static void SetText(Control c, string? value) => c.SetValue(TextProperty, value);

    /// <summary>Where <paramref name="search"/> (trimmed, any case) is in <paramref name="text"/>.</summary>
    internal static IEnumerable<(int Start, int Length)> In(string? text, string? search)
    {
        search = search?.Trim();
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(search)) yield break;
        for (var at = 0; (at = text.IndexOf(search, at, StringComparison.OrdinalIgnoreCase)) >= 0; at += search.Length) yield return (at, search.Length);
    }
}
