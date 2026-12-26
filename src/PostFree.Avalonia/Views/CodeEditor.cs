using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Search;

namespace PostFree.Desktop.Views;

/// <summary>
/// AvaloniaEdit with a bindable <see cref="Code"/> (TextEditor.Text isn't a styled property) and <see cref="Syntax"/>.
/// Read-only editors bind <c>Document</c> instead (built off the UI thread) and never copy their text back out.
/// <c>IsReadOnly</c>, <c>WordWrap</c>, <c>ShowLineNumbers</c> and <c>Document</c> are TextEditor's own styled properties.
/// </summary>
public sealed partial class CodeEditor : TextEditor
{
    public static readonly StyledProperty<string> CodeProperty =
        AvaloniaProperty.Register<CodeEditor, string>(nameof(Code), "", defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string> SyntaxProperty = AvaloniaProperty.Register<CodeEditor, string>(nameof(Syntax), "");

    // Uses TextEditor's template (AvaloniaEdit's Fluent theme, included in App.axaml).
    protected override Type StyleKeyOverride => typeof(TextEditor);

    bool _pushing;

    public CodeEditor()
    {
        WatchTheme(); // one reference check per editor
        Background = Brushes.Transparent;
        Padding = new Thickness(4);
        Options.EnableHyperlinks = false;
        Options.EnableEmailHyperlinks = false;
        Options.HighlightCurrentLine = true;
        Resource(this, FontFamilyProperty, "MonoFont");
        Resource(this, FontSizeProperty, "EditorFontSize");
        ApplyEditorPreferences();
        Resource(this, ForegroundProperty, "TextFillColorPrimaryBrush");
        Resource(this, LineNumbersForegroundProperty, "TextFillColorTertiaryBrush");
        // Folding markers (inherited by the margin ResponseFolding installs): AvaloniaEdit's default is a white box.
        SetValue(FoldingMargin.FoldingMarkerBackgroundBrushProperty, Brushes.Transparent);
        Resource(this, FoldingMargin.FoldingMarkerBrushProperty, "TextFillColorTertiaryBrush");
        Resource(this, FoldingMargin.SelectedFoldingMarkerBackgroundBrushProperty, "SubtleFillColorSecondaryBrush");
        Resource(this, FoldingMargin.SelectedFoldingMarkerBrushProperty, "TextFillColorPrimaryBrush");
        Resource(TextArea, TextArea.SelectionBrushProperty, "EditorSelectionBrush");
        TextArea.SelectionBorder = null;
        Resource(TextArea, TextArea.SelectionForegroundProperty, "TextFillColorPrimaryBrush");
        Resource(TextArea, TextArea.CaretBrushProperty, "TextFillColorPrimaryBrush");
        Resource(TextArea.TextView, TextView.CurrentLineBackgroundProperty, "EditorCurrentLineBrush");
        TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        // Ctrl+F find, Ctrl+H replace (F3 / Shift+F3 next / previous, Esc closes): AvaloniaEdit's own search panel.
        Resource(this, SearchResultsBrushProperty, "EditorSearchMarkerBrush");
        InitEditing(); // CodeEditor.Editing.cs: context menu, auto-closing brackets
        _variables = new VariableColorizer(this); // {{variable}} colours, hover and Ctrl+Click (editable editors)
        ScriptCompletion.Attach(this); // pf.* in script editors, {{variables}} on Ctrl+Space in the others
    }

    /// <summary>A DynamicResource binding resolved against this editor (follows its theme variant).</summary>
    void Resource(AvaloniaObject target, AvaloniaProperty property, string key) => target.Bind(property, this.GetResourceObservable(key));

    public string Code
    {
        get => GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    public string Syntax
    {
        get => GetValue(SyntaxProperty);
        set => SetValue(SyntaxProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CodeProperty)
        {
            var value = change.GetNewValue<string?>() ?? "";
            if (!_pushing && Text != value) Text = value;
        }
        else if (change.Property == SyntaxProperty) SyntaxHighlighting = Highlighting(change.GetNewValue<string?>());
        else if (change.Property == VariableHighlight.IsEnabledProperty || change.Property == IsReadOnlyProperty) Redraw();
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        // Read-only, or bound through Document instead of Code (a large example body): nothing to push back, and Text would copy
        // a possibly huge document per keystroke.
        if (IsReadOnly || !IsSet(CodeProperty)) return;
        _pushing = true;
        SetCurrentValue(CodeProperty, Text); // keeps OneWay bindings intact
        _pushing = false;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyntaxColorsChanged += Redraw;
        PreferencesChanged += ApplyEditorPreferences;
        ApplyEditorPreferences(); // changed while detached
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        SyntaxColorsChanged -= Redraw;
        PreferencesChanged -= ApplyEditorPreferences;
        base.OnDetachedFromVisualTree(e);
    }

    // ---- Preferences → Editor: wrap, indentation, line numbers and bracket closing for every editor ----

    static (bool Wrap, bool Tabs, int Indent, bool LineNumbers, bool AutoClose) _preferences = (false, false, 2, true, true);
    static event Action? PreferencesChanged;

    /// <summary>Called by <see cref="Ui.ApplyPreferences"/>; open editors follow at once.</summary>
    internal static void ApplyPreferences(Preferences p)
    {
        var next = (p.WrapLines, p.IndentWithTabs, p.IndentSize, p.ShowLineNumbers, p.AutoCloseBrackets);
        if (_preferences == next) return;
        _preferences = next;
        PreferencesChanged?.Invoke();
    }

    void ApplyEditorPreferences()
    {
        // Style priority: an editor that sets WordWrap or ShowLineNumbers itself (XAML, its context menu) keeps its own value.
        SetValue(WordWrapProperty, _preferences.Wrap, BindingPriority.Style);
        SetValue(ShowLineNumbersProperty, _preferences.LineNumbers, BindingPriority.Style);
        if (Options.ConvertTabsToSpaces == _preferences.Tabs) Options.ConvertTabsToSpaces = !_preferences.Tabs;
        if (Options.IndentationSize != _preferences.Indent) Options.IndentationSize = _preferences.Indent;
    }

    void Redraw() => TextArea.TextView.Redraw();

    // ---- Syntax colors (the WPF app's ThemeResources.ApplySyntaxColors) ----

    /// <summary>Raised after the syntax colors changed (theme switch, all definitions loaded); open editors redraw.</summary>
    static event Action? SyntaxColorsChanged;

    /// <summary>Resolved once per name; HighlightingManager loads each definition lazily on first use.</summary>
    static readonly Dictionary<string, IHighlightingDefinition?> Definitions = [];

    /// <summary>Every built-in definition that loads, once the pool has loaded them, so recoloring can walk them all on the UI thread.</summary>
    static IHighlightingDefinition[]? _all;

    static CodeEditor()
    {
        VariableHighlight.IsEnabledProperty.OverrideDefaultValue<CodeEditor>(true);
        // Read-only editors find but never replace (Ctrl+H or the panel's own toggle).
        SearchPanel.IsReplaceModeProperty.Changed.AddClassHandler<SearchPanel>((panel, _) =>
        {
            if (panel.IsReplaceMode && panel.TextEditor is { IsReadOnly: true }) panel.IsReplaceMode = false;
        });
        if (Application.Current is null) return; // designer
        WatchTheme();
        // Recoloring every definition needs them all loaded (tens of ms, including the ones HTML imports): that runs on the pool.
        Task.Run(() => HighlightingManager.Instance.HighlightingDefinitions.Where(Loads).ToArray())
            .ContinueWith(t => Dispatcher.UIThread.Post(() =>
            {
                _all = t.Result;
                ApplySyntaxColors();
            }), TaskScheduler.Default);
    }

    static Application? _watched;

    /// <summary>Recolors on theme changes of the current Application. Re-checked per editor: test hosts start a new Application
    /// per test, and a handler on the first one would leave later ones with stale colors.</summary>
    static void WatchTheme()
    {
        if (Application.Current is not { } app || ReferenceEquals(app, _watched)) return;
        _watched = app;
        app.ActualThemeVariantChanged += (_, _) => ApplySyntaxColors();
        if (_all is not null) ApplySyntaxColors();
    }

    /// <summary>Loads a delay-loaded definition; false for a broken one (AvaloniaEdit 12.0.0 ships one whose main rule set is missing).</summary>
    static bool Loads(IHighlightingDefinition? definition)
    {
        if (definition is null) return false;
        try
        {
            _ = definition.NamedHighlightingColors.Any();
            return true;
        }
        catch (HighlightingDefinitionInvalidException) { return false; }
    }

    static IHighlightingDefinition? Highlighting(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (Definitions.TryGetValue(name, out var def)) return def;
        def = HighlightingManager.Instance.GetDefinition(name);
        Definitions[name] = def = Loads(def) ? def : null;
        if (def?.Name == "JavaScript") ExtendJavaScript(def);
        if (def is not null) Recolor(def, Application.Current?.ActualThemeVariant);
        return def;
    }

    // The built-in JavaScript mode colors keywords, strings, numbers and comments only, so a script (mostly pf.* calls) read as
    // plain text. Added after its own rules, which win at the same position (`if (` stays a keyword); recolored with the rest.
    static readonly HighlightingColor JsCall = new() { Name = "JavaScriptFunctionCall" }, JsMember = new() { Name = "JavaScriptProperty" };

    static void ExtendJavaScript(IHighlightingDefinition js)
    {
        const string id = @"[A-Za-z_$][\w$]*";
        js.MainRuleSet.Rules.Add(new() { Regex = new(id + @"(?=\s*\()"), Color = JsCall });                                  // upsert(
        js.MainRuleSet.Rules.Add(new() { Regex = new($@"(?<=\.\s*){id}|(?<=[{{,]\s*){id}(?=\s*:)"), Color = JsMember }); // .request, { key:
    }

    static void ApplySyntaxColors()
    {
        var theme = Application.Current?.ActualThemeVariant;
        // Before the pool has loaded them all, only the definitions in use: walking all would load the rest on the UI thread. The
        // ones in use count after that too: _all is the startup snapshot, and the app's own (YAML) register later.
        foreach (var definition in (_all ?? []).Concat(Definitions.Values.OfType<IHighlightingDefinition>()).Distinct())
            Recolor(definition, theme);
        SyntaxColorsChanged?.Invoke();
    }

    /// <summary>Recolors a built-in definition in place by mapping each named color to a palette role (Colors.axaml).</summary>
    static void Recolor(IHighlightingDefinition definition, ThemeVariant? theme)
    {
        if (Application.Current is not { } app) return;
        foreach (var color in definition.Name == "JavaScript" ? definition.NamedHighlightingColors.Append(JsCall).Append(JsMember)
                     : definition.NamedHighlightingColors)
        {
            if (color.IsFrozen) continue;
            color.Foreground = Role(color.Name) is { } role && app.TryGetResource(role, theme, out var value) && value is Color c
                ? new SimpleHighlightingBrush(c) : null;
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
