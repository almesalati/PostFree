using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;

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
        FontFamily = new FontFamily("Cascadia Mono, Consolas");
        FontSize = 13;
        ShowLineNumbers = true;
        Background = Brushes.Transparent;
        Padding = new Thickness(4);
        Options.EnableHyperlinks = false;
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
        _pushing = true;
        SetCurrentValue(CodeProperty, Text); // keeps OneWay bindings intact
        _pushing = false;
    }
}
