using System.Xml;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The "YAML" highlighting for CodeEditor (AvaloniaEdit has none): comments, keys, quoted strings, Jinja <c>{{ }}</c>, booleans,
/// numbers and list dashes, in the palette roles CodeEditor recolours by name (Comment, Property, String, Function...).
/// </summary>
public static class YamlSyntax
{
    public const string Name = "YAML";
    static bool _registered;

    const string Xshd = """
        <SyntaxDefinition name="YAML" extensions=".yml;.yaml" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
          <Color name="Comment" foreground="#008000" />
          <Color name="String" foreground="#A31515" />
          <Color name="Property" foreground="#0451A5" />
          <Color name="Function" foreground="#795E26" />
          <Color name="Keyword" foreground="#0000FF" />
          <Color name="Number" foreground="#098658" />
          <Color name="Punctuation" foreground="#808080" />
          <RuleSet>
            <Span color="Comment" begin="(?&lt;=^|\s)#" />
            <Span color="Function" begin="\{\{|\{%" end="\}\}|%\}" />
            <Span color="String" begin="(?&lt;=(^|[:\-\[,{])\s*)&quot;" end="&quot;">
              <RuleSet><Span begin="\\" end="." /></RuleSet>
            </Span>
            <Span color="String" begin="(?&lt;=(^|[:\-\[,{])\s*)'" end="'" />
            <Rule color="Property">[^\s#'"\-][^:#]*?(?=:(\s|$))</Rule>
            <Rule color="Keyword">(?&lt;=(:|-)\s+)(true|false|yes|no|null|True|False|on|off|~)\s*$</Rule>
            <Rule color="Number">(?&lt;=(:|-)\s+)-?\d+(\.\d+)?\s*$</Rule>
            <Rule color="Punctuation">^\s*-(?=\s|$)|^---$|(?&lt;=:\s*)[|&gt;][-+0-9]*\s*$</Rule>
          </RuleSet>
        </SyntaxDefinition>
        """;

    /// <summary>Registers the definition once; views that show YAML call it before their editors set Syntax.</summary>
    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        using var reader = XmlReader.Create(new StringReader(Xshd));
        var definition = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        HighlightingManager.Instance.RegisterHighlighting(Name, [".yml", ".yaml"], definition);
    }
}

/// <summary>
/// One field of a task's form, built for its parameter's type only (a choice list, a multi-line box, or a text field with
/// <c>{{ </c> completion): label, input, inline error, help. Built in code so a form holds one input per parameter, not three.
/// </summary>
public sealed class AnsibleParamTemplate : IDataTemplate
{
    public static AnsibleParamTemplate Instance { get; } = new();

    public bool Match(object? data) => data is AnsibleParamViewModel;

    public Control? Build(object? param)
    {
        if (param is not AnsibleParamViewModel p) return null;
        var panel = new StackPanel { Spacing = 2, Margin = Resource<Thickness>("Gap8B") };
        var label = new TextBlock { Theme = AppThemes.Get("MonoFieldLabelTheme"), Text = p.Label };
        ToolTip.SetTip(label, p.Help);
        panel.Children.Add(label);
        Control input;
        if (p.IsChoice)
        {
            var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = p.Options };
            combo.Bind(SelectingItemsControl.SelectedItemProperty, new ReflectionBinding(nameof(AnsibleParamViewModel.Choice)) { Mode = BindingMode.TwoWay });
            input = combo;
        }
        else if (p.IsMultiline)
        {
            var box = new TextBox { Theme = AppThemes.Get("MonoTextBoxTheme"), AcceptsReturn = true, MinHeight = 56, MaxHeight = 220, PlaceholderText = p.Placeholder };
            box.Bind(TextBox.TextProperty, new ReflectionBinding(nameof(AnsibleParamViewModel.Value)) { Mode = BindingMode.TwoWay });
            input = box;
        }
        else
        {
            var box = new CompletionBox { PlaceholderText = p.Placeholder };
            box.Bind(AutoCompleteBox.TextProperty, new ReflectionBinding(nameof(AnsibleParamViewModel.Value)) { Mode = BindingMode.TwoWay });
            box.Bind(ItemsControl.ItemsSourceProperty, new ReflectionBinding("Completions.Variables"));
            input = box;
        }
        AutomationProperties.SetName(input, p.Param.Name);
        panel.Children.Add(input);
        var error = new TextBlock { Theme = AppThemes.Get("CaptionErrorTextTheme") };
        error.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(AnsibleParamViewModel.Error)));
        error.Bind(Visual.IsVisibleProperty, new ReflectionBinding(nameof(AnsibleParamViewModel.Error)) { Converter = ObjectConverters.IsNotNull });
        panel.Children.Add(error);
        panel.Children.Add(new TextBlock { Theme = AppThemes.Get("HintTextTheme"), Text = p.Help });
        return panel;
    }

    static T Resource<T>(string key) => (T)Application.Current!.FindResource(key)!;
}

/// <summary>
/// A text field with completion: <c>{{ </c> offers variables (the inserted text closes the expression), or, with
/// <see cref="IsList"/>, the last comma-separated item completes from the items (handler names for notify).
/// </summary>
public sealed class CompletionBox : AutoCompleteBox
{
    public static readonly StyledProperty<bool> IsListProperty = AvaloniaProperty.Register<CompletionBox, bool>(nameof(IsList));

    protected override Type StyleKeyOverride => typeof(AutoCompleteBox);

    public CompletionBox()
    {
        FilterMode = AutoCompleteFilterMode.Custom;
        MinimumPrefixLength = 1;
        MaxDropDownHeight = 260;
        ItemFilter = (search, item) => item is string s && Matches(search ?? "", s, IsList);
        TextSelector = (search, item) => Complete(search ?? "", item ?? "", IsList);
    }

    public bool IsList
    {
        get => GetValue(IsListProperty);
        set => SetValue(IsListProperty, value);
    }

    /// <summary>The typed part being completed and where it starts; null when there is nothing to complete.</summary>
    static (int Start, string Partial)? Partial(string text, bool list)
    {
        if (list)
        {
            var comma = text.LastIndexOf(',');
            return (comma + 1, text[(comma + 1)..].TrimStart());
        }
        var open = text.LastIndexOf("{{", StringComparison.Ordinal);
        if (open < 0 || text.IndexOf("}}", open, StringComparison.Ordinal) >= 0) return null;
        return (open, text[(open + 2)..].TrimStart());
    }

    public static bool Matches(string text, string item, bool list) =>
        Partial(text, list) is { } p && (p.Partial.Length > 0 || !list) && item.StartsWith(p.Partial, StringComparison.OrdinalIgnoreCase) && item != p.Partial;

    public static string Complete(string text, string item, bool list)
    {
        if (Partial(text, list) is not { } p) return text;
        return list ? text[..p.Start] + (p.Start > 0 ? " " : "") + item : text[..p.Start] + "{{ " + item + " }}";
    }
}
