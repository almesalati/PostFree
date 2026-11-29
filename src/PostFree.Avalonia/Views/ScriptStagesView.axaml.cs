using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit.Document;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class ScriptStagesView : UserControl
{
    ScriptStepViewModel? _dragged;

    public ScriptStagesView()
    {
        InitializeComponent();
        ShortcutText.Adapt(this);
        foreach (var list in new[] { PreList, PostList })
        {
            // Tunnel: runs before the ListBox's own arrow / Space handling.
            list.AddHandler(KeyDownEvent, OnListKeyDown, RoutingStrategies.Tunnel);
            list.AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            list.AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            list.AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        }
    }

    ScriptStageViewModel? StageOf(object? list) => DataContext is ScriptsViewModel vm
        ? list == PreList ? vm.PreRequest : list == PostList ? vm.PostResponse : null
        : null;

    void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (StageOf(sender) is not { } stage) return;
        var command = (e.Key, e.KeyModifiers) switch
        {
            (Key.Up, KeyModifiers.Alt) => stage.MoveUpCommand,
            (Key.Down, KeyModifiers.Alt) => stage.MoveDownCommand,
            _ when ShortcutKeys.Matches(AppShortcuts.DeleteStep, e) => stage.RemoveCommand,
            _ when ShortcutKeys.Matches(AppShortcuts.ToggleStep, e) => stage.ToggleEnabledCommand,
            _ when ShortcutKeys.Matches(AppShortcuts.AddStep, e) => stage.AddCommand,
            _ => null,
        };
        if (command is not null)
        {
            command.Execute(null);
            e.Handled = true;
            // Keep keyboard focus on the (moved / new) selected row so repeated Alt+Up keeps going.
            if (sender is ListBox list && stage.SelectedStep is { } s) list.ContainerFromItem(s)?.Focus();
        }
        else if (ShortcutKeys.Matches(AppShortcuts.RenameStep, e) && stage.SelectedStep is not null)
        {
            var box = stage == ((ScriptsViewModel)DataContext!).PreRequest ? PreName : PostName;
            box.Focus();
            box.SelectAll();
            e.Handled = true;
        }
    }

    // NOTE: drag reorder is press on a row, release on another (no drop indicator or ghost row). Upgrade to DragDrop with an
    // insertion adorner if users miss the visual feedback.
    void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragged = e.GetCurrentPoint(sender as Visual).Properties.IsLeftButtonPressed && (e.Source as Visual)?.FindAncestorOfType<CheckBox>(includeSelf: true) is null
            ? RowAt(sender as ListBox, e) : null;
    }

    void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragged is not null && sender is ListBox list)
            list.Cursor = RowAt(list, e) is { } over && over != _dragged ? new Cursor(StandardCursorType.DragMove) : Cursor.Default;
    }

    void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is ListBox list) list.Cursor = Cursor.Default;
        if (_dragged is { } from && RowAt(sender as ListBox, e) is { } to && StageOf(sender) is { } stage)
            stage.Move(stage.Steps.IndexOf(from), stage.Steps.IndexOf(to));
        _dragged = null;
    }

    // ---- Snippets and problems ----

    /// <summary>
    /// The stage's snippets (<see cref="ScriptSnippets"/>) by category; a post-response step of a request with a response also gets
    /// "Generate tests from the response". Built on open, so the list follows the response.
    /// </summary>
    void Snippets_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var pre = button == PreSnippets;
        var stage = pre ? ScriptStage.PreRequest : ScriptStage.PostResponse;
        var editor = pre ? PreEditor : PostEditor;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        if (!pre && VariableMenu.FindTab(this) is RequestTabViewModel { Response.Shown.Data: not null } tab)
        {
            menu.Items.Add(new MenuItem
            {
                Header = "Generate tests from the response",
                Command = tab.GenerateTestsCommand,
                Icon = new FluentIcons.Avalonia.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Wand },
            });
            menu.Items.Add(new Separator());
        }
        foreach (var group in ScriptSnippets.For(stage).GroupBy(s => s.Category))
        {
            var sub = new MenuItem { Header = group.Key };
            foreach (var snippet in group)
            {
                var item = new MenuItem { Header = snippet.Label };
                ToolTip.SetTip(item, snippet.Doc);
                item.Click += (_, _) => Insert(editor, snippet);
                sub.Items.Add(item);
            }
            menu.Items.Add(sub);
        }
        menu.ShowAt(button);
    }

    /// <summary>At the caret on a blank line, else on a new line after the caret's, with that line's indentation; the caret lands on
    /// the snippet's placeholder.</summary>
    internal static void Insert(CodeEditor editor, ScriptSnippet snippet)
    {
        var doc = editor.Document;
        var line = doc.GetLineByOffset(Math.Min(editor.CaretOffset, doc.TextLength));
        var text = doc.GetText(line);
        var indent = text[..(text.Length - text.TrimStart(' ', '\t').Length)];
        var blank = string.IsNullOrWhiteSpace(text);
        var at = blank ? editor.CaretOffset : line.EndOffset;
        var prefix = blank ? "" : "\n" + indent;
        var (body, caret) = ScriptSnippets.Expand(snippet, indent);
        doc.Insert(at, prefix + body);
        editor.CaretOffset = at + prefix.Length + caret;
        editor.TextArea.Focus();
    }

    void Problem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CodeEditor { Document: { } doc } editor } || ScriptProblemMark.GetProblem(editor) is not { } p) return;
        var line = Math.Clamp(p.Line, 1, doc.LineCount);
        var column = Math.Clamp(p.Column, 1, doc.GetLineByNumber(line).Length + 1);
        editor.TextArea.Caret.Location = new TextLocation(line, column);
        editor.ScrollTo(line, column);
        editor.TextArea.Focus();
    }

    /// <summary>The step under the pointer (hit-tested: the pressed row keeps pointer capture, so e.Source is no help).</summary>
    static ScriptStepViewModel? RowAt(ListBox? list, PointerEventArgs e) =>
        list?.InputHitTest(e.GetPosition(list)) is Visual hit && hit.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: ScriptStepViewModel step }
            ? step : null;
}

/// <summary>
/// <c>views:ScriptProblemMark.Problem="{Binding …Problem}"</c> on a script <see cref="CodeEditor"/>: a wavy underline from the problem's
/// column to the end of its line, with the message on hover (the SQL editor's <see cref="SqlEditorMarks"/>, without statement washes).
/// Editing clears it until the next check sets a new problem.
/// </summary>
public static class ScriptProblemMark
{
    public static readonly AttachedProperty<ScriptProblem?> ProblemProperty =
        AvaloniaProperty.RegisterAttached<CodeEditor, ScriptProblem?>("Problem", typeof(ScriptProblemMark));

    static readonly ConditionalWeakTable<CodeEditor, SqlEditorMarks> Marks = new();

    static ScriptProblemMark() => ProblemProperty.Changed.AddClassHandler<CodeEditor>((editor, _) =>
        // After this binding round: switching steps replaces the text too, and that edit would clear a mark placed before it.
        Dispatcher.UIThread.Post(() => Show(editor), DispatcherPriority.Background));

    public static ScriptProblem? GetProblem(CodeEditor editor) => editor.GetValue(ProblemProperty);
    public static void SetProblem(CodeEditor editor, ScriptProblem? value) => editor.SetValue(ProblemProperty, value);

    static void Show(CodeEditor editor)
    {
        var p = GetProblem(editor);
        if (p is null && !Marks.TryGetValue(editor, out _)) return; // nothing drawn yet: no renderer needed
        var marks = Marks.GetValue(editor, e => new SqlEditorMarks(e, statements: false));
        var doc = editor.Document;
        if (p is null || p.Line < 1 || p.Line > doc.LineCount)
        {
            marks.SetError(null, 0, null);
            return;
        }
        var line = doc.GetLineByNumber(p.Line);
        var start = line.Offset + Math.Clamp(p.Column - 1, 0, line.Length);
        if (start == line.EndOffset && line.Length > 0) start--; // at the end of the line (a missing token): its last character
        marks.SetError(start, Math.Max(1, line.EndOffset - start), p.Text);
    }
}
