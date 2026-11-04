using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// <c>views:ScriptCompletion.IsEnabled="True" views:ScriptCompletion.Stage="PostResponse"</c> on a script <see cref="CodeEditor"/>:
/// <c>pm.*</c>, variable, response header and JSON body suggestions (<see cref="ScriptCompletions"/>) in AvaloniaEdit's completion
/// popup, the selected item's signature and doc beside it. Opens after <c>.</c>, <c>("</c>, <c>('</c> and <c>{{</c> (not inside comments or
/// unrelated strings) and on Ctrl+Space; typing filters, Tab / Enter accept, Esc closes. Variables and the last response are read
/// from the tab view-model when the popup opens; ranking runs on the pool (the JSON body's paths are parsed there, once per response).
/// </summary>
public static class ScriptCompletion
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<CodeEditor, bool>("IsEnabled", typeof(ScriptCompletion));

    public static readonly AttachedProperty<ScriptStage> StageProperty =
        AvaloniaProperty.RegisterAttached<CodeEditor, ScriptStage>("Stage", typeof(ScriptCompletion));

    public static bool GetIsEnabled(CodeEditor editor) => editor.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(CodeEditor editor, bool value) => editor.SetValue(IsEnabledProperty, value);
    public static ScriptStage GetStage(CodeEditor editor) => editor.GetValue(StageProperty);
    public static void SetStage(CodeEditor editor, ScriptStage value) => editor.SetValue(StageProperty, value);

    const int MaxRecent = 50;
    static readonly Uri StylesUri = new("avares://PostFree/Themes/Completion.axaml");

    /// <summary>Accepted labels, most recent first (ranking tie-break, this session only).</summary>
    static readonly List<string> Recent = [];
    static CompletionWindow? _window;
    /// <summary>Bumped per request: a slower earlier result never opens over a newer one.</summary>
    static int _generation;

    /// <summary>
    /// Hooks every <see cref="CodeEditor"/> (from its constructor). A script editor (<see cref="IsEnabledProperty"/>) completes
    /// <c>pm.*</c> and the rest; any other editable editor with variable highlighting (request body, messages) completes
    /// <c>{{variables}}</c> on Ctrl+Space and after <c>{{</c>. gRPC message editors have their own completion.
    /// </summary>
    internal static void Attach(CodeEditor editor)
    {
        editor.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        // After the text area inserted the character (and CodeEditor its auto-closing pair).
        editor.AddHandler(InputElement.TextInputEvent, OnTextInput, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>Which completion <paramref name="editor"/> gets: true scripts, false variables only, null none (read-only, gRPC, no variables).</summary>
    static bool? Mode(CodeEditor editor) =>
        editor.IsReadOnly || GrpcCompletion.GetIsEnabled(editor) ? null
        : GetIsEnabled(editor) ? true
        : VariableHighlight.GetIsEnabled(editor) ? false : null;

    static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.Control || sender is not CodeEditor editor || Mode(editor) is null) return;
        e.Handled = true;
        Open(editor, fromTyping: false);
    }

    static void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (sender is not CodeEditor editor || e.Text is not [var c] || Mode(editor) is not { } script) return;
        // Word characters filter the open list (and '/', for require('scripts/auth/…')); anything else ends the word being completed.
        if (_window is not null && !(char.IsLetterOrDigit(c) || c is '_' or '$' or '-' or '/')) _window.Close();
        var caret = editor.CaretOffset;
        var before = caret >= 2 ? editor.Document.GetCharAt(caret - 2) : '\0';
        if (!script)
        {
            // Variables only: after {{, and on a dot inside one (the infra. submenu levels).
            if (c == '{' && before == '{' || c == '.' && VariableCompletion.InsideBraces(LineBefore(editor.Document, caret))) Open(editor);
            return;
        }
        if (c == '.' || c is '"' or '\'' && before == '(') Open(editor);
        else if (c == '{' && before == '{') Open(editor, variablesOnly: true); // {{ in code is a block, not a variable
    }

    /// <summary><paramref name="fromTyping"/>: opened by a trigger character, after Preferences → Autocomplete delay (Ctrl+Space: at once).</summary>
    static async void Open(CodeEditor editor, bool variablesOnly = false, bool fromTyping = true)
    {
        var generation = ++_generation;
        if (fromTyping && AppSettings.Current?.Preferences.AutocompleteDelayMs is int delay && delay > 0)
        {
            await Task.Delay(delay);
            if (generation != _generation) return;
        }
        var ctx = Context(editor);
        var (text, caret) = (editor.Text, editor.CaretOffset);
        var script = GetIsEnabled(editor);
        var result = await Task.Run(() => script ? ScriptCompletions.Complete(text, caret, ctx) : ScriptCompletions.CompleteVariable(text, caret, ctx));

        var doc = editor.Document;
        var now = editor.CaretOffset;
        // Only typing at the caret may have happened meanwhile; anything else (a click, a paste elsewhere) drops the result.
        if (generation != _generation || result.Items.Count == 0 || variablesOnly && result.Items[0].Kind != CompletionKind.Variable
            || !editor.TextArea.IsKeyboardFocusWithin
            || now < result.Start || now - caret != doc.TextLength - text.Length) return;
        var typed = doc.GetText(result.Start, now - result.Start);
        if (typed.Any(char.IsWhiteSpace)) return;

        _window?.Close();
        var window = new CompletionWindow(editor.TextArea) { StartOffset = result.Start, EndOffset = now, CloseWhenCaretAtBeginning = false };
        window.Styles.Add(new StyleInclude(StylesUri) { Source = StylesUri });
        window.CompletionList.CompletionAcceptKeys = [Key.Enter, Key.Tab];
        var data = window.CompletionList.CompletionData;
        for (var i = 0; i < result.Items.Count; i++) data.Add(new Entry(result.Items[i], result.Items.Count - i));
        window.Closed += (_, _) => { if (_window == window) _window = null; };
        _window = window;
        window.Show();
        // Not SelectItem(typed): that re-filters with AvaloniaEdit's matcher and would drop Core's fuzzy matches.
        // NOTE: live filtering after this keystroke is AvaloniaEdit's (prefix, substring, camel case), not Core's fuzzy ranking.
        window.CompletionList.SelectedItem = data[0];
    }

    static string LineBefore(TextDocument doc, int caret)
    {
        var line = doc.GetLineByOffset(caret);
        return doc.GetText(line.Offset, caret - line.Offset);
    }

    /// <summary>Snapshot taken on the UI thread when the popup opens: names only (copied), the response body stays lazy.</summary>
    static CompletionContext Context(CodeEditor editor)
    {
        var tab = VariableMenu.FindTab(editor);
        var stage = GetStage(editor);
        var response = stage == ScriptStage.PostResponse ? (tab as RequestTabViewModel)?.Response?.Data : null;
        return CompletionContext.For(stage, tab is null ? null : VariableMenu.Context(tab), response, [.. Recent], tab?.Owner.Scripts.ModuleNames());
    }

    static void Remember(string label)
    {
        Recent.Remove(label);
        Recent.Insert(0, label);
        if (Recent.Count > MaxRecent) Recent.RemoveAt(MaxRecent);
    }

    sealed class Entry(CompletionItem item, double priority) : ICompletionData
    {
        public IImage Image => null!;
        public string Text => item.Label;
        public object Content => item.Label;
        public double Priority => priority;

        /// <summary>Signature (monospace) over the doc line; built when the item is first selected.</summary>
        public object Description => item.Signature is null && item.Doc is null ? null! : field ??= Describe();

        Control Describe()
        {
            var panel = new StackPanel();
            if (item.Signature is { } signature)
                panel.Children.Add(new TextBlock { Text = signature, TextWrapping = TextWrapping.Wrap, Theme = AppThemes.Get("MonoFieldLabelTheme") });
            if (item.Doc is { } doc) panel.Children.Add(new TextBlock { Text = doc, Theme = AppThemes.Get("HintTextTheme") });
            return panel;
        }

        public void Complete(TextArea textArea, ISegment segment, EventArgs e)
        {
            var at = segment.Offset;
            textArea.Document.Replace(at, segment.Length, item.Insert);
            textArea.Caret.Offset = at + item.Caret;
            Remember(item.Label);
            // A submenu (infra. → item. → field): its next level opens once this window has closed.
            if (item.Reopens && textArea.FindAncestorOfType<CodeEditor>() is { } editor)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => Open(editor, fromTyping: false));
        }
    }
}
