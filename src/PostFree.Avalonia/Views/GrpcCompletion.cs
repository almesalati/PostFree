using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using PostFree.Core.Grpc;
using PostFree.Core.Scripting;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// <c>views:GrpcCompletion.IsEnabled="True"</c> on a gRPC message <see cref="CodeEditor"/>: field names at the caret's message path and
/// enum / bool values (<see cref="GrpcTemplate.Complete"/>) in AvaloniaEdit's completion popup, the field's type and doc beside it.
/// Opens on <c>"</c> and Ctrl+Space; typing filters, Tab / Enter accept, Esc closes. The request type comes from the tab view-model's
/// <see cref="RequestTabViewModel.GrpcInputType"/> (known once the schema is loaded). Same popup pattern as <see cref="ScriptCompletion"/>.
/// </summary>
public static class GrpcCompletion
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<CodeEditor, bool>("IsEnabled", typeof(GrpcCompletion));

    public static bool GetIsEnabled(CodeEditor editor) => editor.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(CodeEditor editor, bool value) => editor.SetValue(IsEnabledProperty, value);

    static readonly Uri StylesUri = new("avares://PostFree/Themes/Completion.axaml");
    static CompletionWindow? _window;
    static int _generation;

    static GrpcCompletion() => IsEnabledProperty.Changed.AddClassHandler<CodeEditor>((editor, e) =>
    {
        editor.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        editor.RemoveHandler(InputElement.TextInputEvent, OnTextInput);
        if (e.NewValue is not true) return;
        editor.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        // After the text area inserted the character (and CodeEditor its auto-closing quote).
        editor.AddHandler(InputElement.TextInputEvent, OnTextInput, RoutingStrategies.Bubble, handledEventsToo: true);
    });

    static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.Control || sender is not CodeEditor { IsReadOnly: false } editor) return;
        e.Handled = true;
        Open(editor, fromTyping: false);
    }

    static void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (sender is not CodeEditor { IsReadOnly: false } editor || e.Text is not [var c]) return;
        if (_window is not null && !(char.IsLetterOrDigit(c) || c is '_')) _window.Close();
        if (c == '"') Open(editor);
    }

    /// <summary><paramref name="fromTyping"/>: opened by a quote, after Preferences → Autocomplete delay (Ctrl+Space: at once).</summary>
    static async void Open(CodeEditor editor, bool fromTyping = true)
    {
        if ((editor.DataContext as RequestTabViewModel)?.GrpcInputType is not { } type) return;
        var generation = ++_generation;
        if (fromTyping && AppSettings.Current?.Preferences.AutocompleteDelayMs is int delay && delay > 0)
        {
            await Task.Delay(delay);
            if (generation != _generation) return;
        }
        var (text, caret) = (editor.Text, editor.CaretOffset);
        var result = await Task.Run(() => GrpcTemplate.Complete(type, text, caret));

        var doc = editor.Document;
        var now = editor.CaretOffset;
        // Only typing at the caret may have happened meanwhile.
        if (generation != _generation || result.Items.Count == 0 || !editor.TextArea.IsKeyboardFocusWithin
            || now < result.Start || now - caret != doc.TextLength - text.Length
            || doc.GetText(result.Start, now - result.Start).Any(char.IsWhiteSpace)) return;

        _window?.Close();
        var window = new CompletionWindow(editor.TextArea) { StartOffset = result.Start, EndOffset = now, CloseWhenCaretAtBeginning = false };
        window.Styles.Add(new StyleInclude(StylesUri) { Source = StylesUri });
        window.CompletionList.CompletionAcceptKeys = [Key.Enter, Key.Tab];
        var data = window.CompletionList.CompletionData;
        for (var i = 0; i < result.Items.Count; i++) data.Add(new Entry(result.Items[i], result.Items.Count - i, result.InString));
        window.Closed += (_, _) => { if (_window == window) _window = null; };
        _window = window;
        window.Show();
        window.CompletionList.SelectedItem = data[0];
    }

    sealed class Entry(CompletionItem item, double priority, bool inString) : ICompletionData
    {
        public IImage Image => null!;
        public string Text => item.Label;
        public object Content => item.Label;
        public double Priority => priority;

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
            var (at, length, document) = (segment.Offset, segment.Length, textArea.Document);
            // The insert closes the string itself: drop the auto-inserted closing quote.
            if (inString && at + length < document.TextLength && document.GetCharAt(at + length) == '"') length++;
            document.Replace(at, length, item.Insert);
            textArea.Caret.Offset = at + item.Caret;
        }
    }
}
