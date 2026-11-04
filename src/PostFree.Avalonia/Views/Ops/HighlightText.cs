using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace PostFree.Desktop.Views;

/// <summary>
/// A text block that shows <see cref="Value"/> with the matches of <see cref="Pattern"/> as <c>Run.match</c> (accent, semibold), on one
/// trimmed line or wrapped (<see cref="Wrap"/>). Runs are built only when a row is realized, so a long virtualized log costs nothing extra.
/// </summary>
public sealed class HighlightText : TextBlock
{
    public static readonly StyledProperty<string?> ValueProperty = AvaloniaProperty.Register<HighlightText, string?>(nameof(Value));
    public static readonly StyledProperty<Regex?> PatternProperty = AvaloniaProperty.Register<HighlightText, Regex?>(nameof(Pattern));
    public static readonly StyledProperty<bool> WrapProperty = AvaloniaProperty.Register<HighlightText, bool>(nameof(Wrap));

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public HighlightText() => TextTrimming = TextTrimming.CharacterEllipsis;

    public string? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public Regex? Pattern { get => GetValue(PatternProperty); set => SetValue(PatternProperty, value); }
    public bool Wrap { get => GetValue(WrapProperty); set => SetValue(WrapProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == PatternProperty) Rebuild();
        else if (change.Property == WrapProperty)
            (TextWrapping, TextTrimming) = Wrap ? (TextWrapping.Wrap, TextTrimming.None) : (TextWrapping.NoWrap, TextTrimming.CharacterEllipsis);
    }

    void Rebuild()
    {
        var text = Value ?? "";
        MatchCollection? matches = null;
        if (Pattern is { } p && text.Length > 0)
            try
            {
                matches = p.Matches(text);
                _ = matches.Count; // evaluates now, inside the try
            }
            catch (RegexMatchTimeoutException) { matches = null; }
        if (matches is not { Count: > 0 })
        {
            Inlines = null;
            Text = text;
            return;
        }
        var inlines = new InlineCollection();
        var at = 0;
        foreach (Match m in matches)
        {
            if (m.Length == 0) continue;
            if (m.Index > at) inlines.Add(new Run(text[at..m.Index]));
            inlines.Add(new Run(m.Value) { Classes = { "match" } });
            at = m.Index + m.Length;
        }
        if (at < text.Length) inlines.Add(new Run(text[at..]));
        Inlines = inlines;
    }
}
