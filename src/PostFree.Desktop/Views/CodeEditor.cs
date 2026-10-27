using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Search;
using PostFree.Desktop.Themes;

namespace PostFree.Desktop.Views;

/// <summary>
/// AvalonEdit with a bindable <see cref="Code"/> (TextEditor.Text isn't a dependency property) and <see cref="Syntax"/>.
/// Read-only editors bind <c>Document</c> instead (built off the UI thread) and never copy their text back out.
/// </summary>
public sealed partial class CodeEditor : TextEditor
{
    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code), typeof(string), typeof(CodeEditor),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, e) => ((CodeEditor)d).OnCodeChanged(e.NewValue as string)));

    public static readonly DependencyProperty SyntaxProperty = DependencyProperty.Register(
        nameof(Syntax), typeof(string), typeof(CodeEditor),
        new PropertyMetadata("", (d, e) => ((CodeEditor)d).SyntaxHighlighting = Highlighting(e.NewValue as string)));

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
        FontSize = 13;
        ShowLineNumbers = true;
        Background = Brushes.Transparent;
        Padding = Pad;
        Options.EnableHyperlinks = false;
        Options.HighlightCurrentLine = true;
        SetResourceReference(FontFamilyProperty, "MonoFont");
        Options.EnableEmailHyperlinks = false;
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        SetResourceReference(LineNumbersForegroundProperty, "TextFillColorTertiaryBrush");
        // Folding markers (inherited by the margin ResponseFolding installs): AvalonEdit's default is a white box.
        SetValue(FoldingMargin.FoldingMarkerBackgroundBrushProperty, Brushes.Transparent);
        SetResourceReference(FoldingMargin.FoldingMarkerBrushProperty, "TextFillColorTertiaryBrush");
        SetResourceReference(FoldingMargin.SelectedFoldingMarkerBackgroundBrushProperty, "SubtleFillColorSecondaryBrush");
        SetResourceReference(FoldingMargin.SelectedFoldingMarkerBrushProperty, "TextFillColorPrimaryBrush");
        TextArea.SetResourceReference(ICSharpCode.AvalonEdit.Editing.TextArea.SelectionBrushProperty, "EditorSelectionBrush");
        TextArea.SelectionBorder = null;
        TextArea.SetResourceReference(ICSharpCode.AvalonEdit.Editing.TextArea.SelectionForegroundProperty, "TextFillColorPrimaryBrush");
        TextArea.TextView.SetResourceReference(ICSharpCode.AvalonEdit.Rendering.TextView.CurrentLineBackgroundProperty, "EditorCurrentLineBrush");
        TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        // Ctrl+F find (F3 / Shift+F3 next / previous, Esc closes).
        SearchPanel.Install(this).SetResourceReference(SearchPanel.MarkerBrushProperty, "EditorSearchMarkerBrush");
        // Syntax colors are recolored in place on theme change; redraw while on screen.
        Loaded += (_, _) => ThemeResources.Changed += Redraw;
        Unloaded += (_, _) => ThemeResources.Changed -= Redraw;
        InitEditing(); // CodeEditor.Editing.cs: context menu, replace, auto-closing brackets
    }

    void Redraw() => TextArea.TextView.Redraw();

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
