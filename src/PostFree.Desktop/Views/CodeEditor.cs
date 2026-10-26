using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Search;
using PostFree.Desktop.Themes;

namespace PostFree.Desktop.Views;

/// <summary>AvalonEdit with a bindable <see cref="Code"/> (TextEditor.Text isn't a dependency property) and <see cref="Syntax"/>.</summary>
public sealed class CodeEditor : TextEditor
{
    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code), typeof(string), typeof(CodeEditor),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, e) => ((CodeEditor)d).OnCodeChanged(e.NewValue as string)));

    public static readonly DependencyProperty SyntaxProperty = DependencyProperty.Register(
        nameof(Syntax), typeof(string), typeof(CodeEditor),
        new PropertyMetadata("", (d, e) => ((CodeEditor)d).SyntaxHighlighting = HighlightingManager.Instance.GetDefinition(e.NewValue as string ?? "")));

    bool _pushing;

    public CodeEditor()
    {
        FontSize = 13;
        ShowLineNumbers = true;
        Background = Brushes.Transparent;
        Padding = new Thickness(4);
        Options.EnableHyperlinks = false;
        Options.HighlightCurrentLine = true;
        SetResourceReference(FontFamilyProperty, "MonoFont");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        SetResourceReference(LineNumbersForegroundProperty, "TextFillColorTertiaryBrush");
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
        _pushing = true;
        SetCurrentValue(CodeProperty, Text); // keeps OneWay bindings intact
        _pushing = false;
    }
}
