using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;

namespace PostFree.Desktop.Views;

/// <summary>
/// AvalonEdit with a bindable <see cref="Code"/> (TextEditor.Text isn't a dependency property) and <see cref="Syntax"/>.
/// Read-only editors bind <c>Document</c> instead (built off the UI thread) and never copy their text back out.
/// </summary>
public sealed class CodeEditor : TextEditor
{
    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code), typeof(string), typeof(CodeEditor),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, e) => ((CodeEditor)d).OnCodeChanged(e.NewValue as string)));

    public static readonly DependencyProperty SyntaxProperty = DependencyProperty.Register(
        nameof(Syntax), typeof(string), typeof(CodeEditor),
        new PropertyMetadata("", (d, e) => ((CodeEditor)d).SyntaxHighlighting = Highlighting(e.NewValue as string)));

    static readonly FontFamily Mono = new("Cascadia Mono, Consolas");
    static readonly Thickness Pad = new(4);

    /// <summary>Resolved once per name; HighlightingManager loads each definition lazily on first use.</summary>
    static readonly Dictionary<string, IHighlightingDefinition?> Definitions = [];

    static IHighlightingDefinition? Highlighting(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (!Definitions.TryGetValue(name, out var def)) Definitions[name] = def = HighlightingManager.Instance.GetDefinition(name);
        return def;
    }

    /// <summary>Loads the common definitions off the UI thread at startup so the first editor doesn't pay for parsing them.</summary>
    public static void Preload() => Task.Run(() =>
    {
        foreach (var name in new[] { "Json", "JavaScript", "XML", "HTML" }) HighlightingManager.Instance.GetDefinition(name);
    });

    bool _pushing;

    public CodeEditor()
    {
        FontFamily = Mono;
        FontSize = 13;
        ShowLineNumbers = true;
        Background = Brushes.Transparent;
        Padding = Pad;
        Options.EnableHyperlinks = false;
        Options.EnableEmailHyperlinks = false;
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        SetResourceReference(LineNumbersForegroundProperty, "TextFillColorTertiaryBrush");
    }

    public string Code
    {
        get => (string)GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    public string Syntax
    {
        get => (string)GetValue(SyntaxProperty);
        set => SetValue(SyntaxProperty, value);
    }

    void OnCodeChanged(string? value)
    {
        if (!_pushing && Text != (value ?? "")) Text = value ?? "";
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (IsReadOnly) return; // nothing to push back, and Text would copy a possibly huge document
        _pushing = true;
        SetCurrentValue(CodeProperty, Text); // keeps OneWay bindings intact
        _pushing = false;
    }
}
