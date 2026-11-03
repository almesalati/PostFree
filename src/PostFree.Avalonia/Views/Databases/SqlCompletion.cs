using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using PostFree.Core.Scripting;
using PostFree.Core.Sql;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// <c>views:SqlCompletion.IsEnabled="True"</c> on a SQL <see cref="CodeEditor"/>: schema-aware suggestions (<see cref="SqlCompletions"/>)
/// from the tab's <see cref="SqlQueryTabViewModel.Schema"/> in AvaloniaEdit's popup. Opens on Ctrl+Space, after a dot, and while typing
/// a word (second letter on); typing filters, Tab / Enter accept, Esc closes. Same popup pattern as <see cref="GrpcCompletion"/>.
/// </summary>
public static class SqlCompletion
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<CodeEditor, bool>("IsEnabled", typeof(SqlCompletion));

    public static bool GetIsEnabled(CodeEditor editor) => editor.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(CodeEditor editor, bool value) => editor.SetValue(IsEnabledProperty, value);

    static readonly Uri StylesUri = new("avares://PostFree/Themes/Completion.axaml");
    static CompletionWindow? _window;
    static int _generation;

    static SqlCompletion() => IsEnabledProperty.Changed.AddClassHandler<CodeEditor>((editor, e) =>
    {
        editor.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        editor.RemoveHandler(InputElement.TextInputEvent, OnTextInput);
        if (e.NewValue is not true) return;
        editor.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        editor.AddHandler(InputElement.TextInputEvent, OnTextInput, RoutingStrategies.Bubble, handledEventsToo: true);
    });

    static SqlClientOptions? Options => AppSettings.Current?.Preferences.Sql;

    static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.Control || sender is not CodeEditor { IsReadOnly: false } editor) return;
        e.Handled = true;
        Open(editor, fromTyping: false);
    }

    static void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (sender is not CodeEditor { IsReadOnly: false } editor || e.Text is not [var c]) return;
        if (Options is { Autocomplete: false } or { AutocompleteWhileTyping: false } && _window is null) return;
        if (_window is not null)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '$')) _window.Close();
            return; // the open list filters itself
        }
        if (c == '.') { Open(editor); return; }
        // A word's second character: enough to rank, and single letters (aliases) don't pop a list.
        var caret = editor.CaretOffset;
        if (char.IsLetter(c) && caret >= 2 && SqlText.IsWordChar(editor.Document.GetCharAt(caret - 2))
            && (caret < 3 || !SqlText.IsWordChar(editor.Document.GetCharAt(caret - 3)))) Open(editor);
    }

    static async void Open(CodeEditor editor, bool fromTyping = true)
    {
        if (editor.DataContext is not SqlQueryTabViewModel tab) return;
        var generation = ++_generation;
        if (fromTyping && AppSettings.Current?.Preferences.AutocompleteDelayMs is int delay && delay > 0)
        {
            await Task.Delay(delay);
            if (generation != _generation) return;
        }
        var schema = tab.Schema ?? SqlSchema.Empty(tab.Connection?.Engine ?? DbEngine.Postgres);
        var (text, caret) = (editor.Text, editor.CaretOffset);
        var result = await Task.Run(() => SqlCompletions.Complete(schema, text, caret));

        var doc = editor.Document;
        var now = editor.CaretOffset;
        if (generation != _generation || result.Items.Count == 0 || !editor.TextArea.IsKeyboardFocusWithin
            || now < result.Start || now - caret != doc.TextLength - text.Length
            || doc.GetText(result.Start, now - result.Start).Any(char.IsWhiteSpace)) return;

        _window?.Close();
        var window = new CompletionWindow(editor.TextArea) { StartOffset = result.Start, EndOffset = now, CloseWhenCaretAtBeginning = false };
        window.Styles.Add(new StyleInclude(StylesUri) { Source = StylesUri });
        window.CompletionList.CompletionAcceptKeys = [Key.Enter, Key.Tab];
        var data = window.CompletionList.CompletionData;
        for (var i = 0; i < result.Items.Count; i++) data.Add(new Entry(result.Items[i], result.Items.Count - i));
        window.Closed += (_, _) => { if (_window == window) _window = null; };
        _window = window;
        window.Show();
        window.CompletionList.SelectedItem = data[0];
    }

    sealed class Entry(CompletionItem item, double priority) : ICompletionData
    {
        public IImage Image => null!;
        public string Text => item.Label;
        public object Content => item.Label;
        public double Priority => priority;

        public object Description => item.Signature is null && item.Doc is null ? null! : field ??= Describe();

        Control Describe()
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = item.Kind.ToString().ToLowerInvariant(), Theme = AppThemes.Get("CountTextTheme") });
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
        }
    }
}
