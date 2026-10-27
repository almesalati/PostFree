using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data.Converters;
using FluentIcons.Common;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public static class PaletteConverters
{
    /// <summary>"Globe24" (the shared icon names carry WPF-UI's size suffix) → <see cref="Symbol.Globe"/>.</summary>
    public static IValueConverter IconSymbol { get; } = new FuncValueConverter<string?, Symbol>(name =>
        Enum.TryParse<Symbol>(name?.TrimEnd("0123456789".ToCharArray()), out var symbol) ? symbol : default);

    /// <summary>A command's shortcut in this platform's terms (Cmd on macOS); request URLs and other hints unchanged.</summary>
    public static IValueConverter Hint { get; } = new FuncValueConverter<PaletteItem?, string>(item =>
        item is null ? "" : item.Payload is ShellCommand ? ShortcutText.Display(item.Hint) : item.Hint);
}

/// <summary>
/// <c>views:FuzzyHighlight.Text="{Binding Title}" views:FuzzyHighlight.Query="{Binding Query}"</c> on a TextBlock: the text with the
/// characters the query matched as <c>Run.match</c> (styled by the view).
/// </summary>
public sealed class FuzzyHighlight : AvaloniaObject
{
    public static readonly AttachedProperty<string?> TextProperty = AvaloniaProperty.RegisterAttached<FuzzyHighlight, TextBlock, string?>("Text");
    public static readonly AttachedProperty<string?> QueryProperty = AvaloniaProperty.RegisterAttached<FuzzyHighlight, TextBlock, string?>("Query");

    public static string? GetText(TextBlock t) => t.GetValue(TextProperty);
    public static void SetText(TextBlock t, string? value) => t.SetValue(TextProperty, value);
    public static string? GetQuery(TextBlock t) => t.GetValue(QueryProperty);
    public static void SetQuery(TextBlock t, string? value) => t.SetValue(QueryProperty, value);

    static FuzzyHighlight()
    {
        TextProperty.Changed.AddClassHandler<TextBlock>((t, _) => Update(t));
        QueryProperty.Changed.AddClassHandler<TextBlock>((t, _) => Update(t));
    }

    static void Update(TextBlock block)
    {
        var text = GetText(block) ?? "";
        var query = (GetQuery(block) ?? "").Trim();
        if (query.StartsWith('>')) query = query[1..].TrimStart(); // "> command" in quick open
        var inlines = new InlineCollection();
        var at = 0;
        foreach (var (start, length) in Matches(query, text))
        {
            if (start > at) inlines.Add(new Run(text[at..start]));
            inlines.Add(new Run(text.Substring(start, length)) { Classes = { "match" } });
            at = start + length;
        }
        if (at < text.Length) inlines.Add(new Run(text[at..]));
        block.Inlines = inlines;
    }

    /// <summary>
    /// The matched ranges, as Core's FuzzyMatch finds them: the first case-insensitive substring, else a greedy left-to-right
    /// subsequence; nothing when the query doesn't match this text (the item matched on its URL or menu path instead).
    /// </summary>
    internal static List<(int Start, int Length)> Matches(string query, string text)
    {
        if (query.Length == 0 || query.Length > text.Length) return [];
        var substring = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (substring >= 0) return [(substring, query.Length)];
        List<(int Start, int Length)> ranges = [];
        var qi = 0;
        for (var ti = 0; ti < text.Length && qi < query.Length; ti++)
        {
            if (char.ToLowerInvariant(text[ti]) != char.ToLowerInvariant(query[qi])) continue;
            qi++;
            if (ranges.Count > 0 && ranges[^1].Start + ranges[^1].Length == ti) ranges[^1] = (ranges[^1].Start, ranges[^1].Length + 1);
            else ranges.Add((ti, 1));
        }
        return qi < query.Length ? [] : ranges;
    }
}
