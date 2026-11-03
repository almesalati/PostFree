using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.Views;

/// <summary>
/// <c>{{variable}}</c> completion in every variable-aware text box (<see cref="VariableHighlight"/> enabled: URL, headers, params,
/// auth, form fields): Ctrl+Space anywhere, typing <c>{{</c>, or a dot inside one (the <c>infra.</c> submenu). Suggestions come from
/// <see cref="ScriptCompletions.CompleteVariable"/> (names of the tab's scopes, fake data); ↑/↓ pick, Enter / Tab accept, Esc closes.
/// Code editors get the same through <see cref="ScriptCompletion"/>.
/// </summary>
public static class VariableCompletion
{
    static Flyout? _flyout;
    static ListBox? _list;
    static TextBox? _target;
    static int _start;
    static bool _accepting;

    /// <summary>Whether the text before the caret ends inside an unclosed <c>{{name</c>.</summary>
    public static bool InsideBraces(ReadOnlySpan<char> before)
    {
        var open = before.LastIndexOf("{{");
        return open >= 0 && before[(open + 2)..].IndexOf("}}") < 0 && before[(open + 2)..].IndexOfAny(" \t\"'") < 0;
    }

    internal static void Attach(TextBox box)
    {
        box.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel); // before the box moves the caret or sends
        box.AddHandler(InputElement.TextInputEvent, OnTextInput, RoutingStrategies.Bubble, handledEventsToo: true);
        box.LostFocus += OnLostFocus;
    }

    internal static void Detach(TextBox box)
    {
        box.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        box.RemoveHandler(InputElement.TextInputEvent, OnTextInput);
        box.LostFocus -= OnLostFocus;
    }

    static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        var box = (TextBox)sender!;
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control)
        {
            if (box.IsReadOnly || Suggest.GetSource(box) is not null) return; // header names etc. suggest their own list
            Open(box);
            e.Handled = true;
            return;
        }
        if (_flyout is not { IsOpen: true } || _target != box) return;
        switch (e.Key)
        {
            case Key.Down: Move(1); break;
            case Key.Up: Move(-1); break;
            case Key.Enter or Key.Tab when _list!.SelectedItem is CompletionItem item: Accept(item); break;
            case Key.Escape: Close(); break;
            default: return;
        }
        e.Handled = true;
    }

    static void Move(int by)
    {
        _list!.SelectedIndex = Math.Clamp(_list.SelectedIndex + by, 0, _list.ItemCount - 1);
        _list.ScrollIntoView(_list.SelectedIndex);
    }

    static void OnTextInput(object? sender, TextInputEventArgs e)
    {
        var box = (TextBox)sender!;
        if (_accepting || box.IsReadOnly || e.Text is not [var c]) return;
        var text = box.Text ?? "";
        var caret = Math.Min(box.CaretIndex, text.Length);
        var open = _flyout is { IsOpen: true } && _target == box;
        if (open && !(char.IsLetterOrDigit(c) || c is '_' or '$' or '-' or '.')) Close();
        else if (open || c == '{' && caret >= 2 && text[caret - 2] == '{' || c == '.' && InsideBraces(text.AsSpan(0, caret))) Open(box);
    }

    static void OnLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_target == sender) Close();
    }

    // NOTE: ranks on the UI thread at each keystroke while open (a few hundred names: well under a millisecond); the pool, as the
    // code editors do, if variable lists ever get that large.
    static void Open(TextBox box)
    {
        if (VariableMenu.FindTab(box) is not { } tab) return;
        var ctx = CompletionContext.For(ScriptStage.PreRequest, VariableMenu.Context(tab));
        var text = box.Text ?? "";
        var result = ScriptCompletions.CompleteVariable(text, Math.Min(box.CaretIndex, text.Length), ctx);
        if (result.Items.Count == 0)
        {
            Close();
            return;
        }
        EnsureFlyout();
        _start = result.Start;
        _list!.ItemsSource = result.Items;
        _list.SelectedIndex = 0;
        if (_target != box || !_flyout!.IsOpen)
        {
            _flyout!.Hide();
            _flyout.OverlayInputPassThroughElement = box; // clicks in the box don't dismiss
            _flyout.ShowAt(box);
        }
        _target = box;
    }

    static void Accept(CompletionItem item)
    {
        if (_target is not { } box) return;
        var text = box.Text ?? "";
        var caret = Math.Clamp(box.CaretIndex, _start, text.Length);
        _accepting = true;
        box.Text = string.Concat(text.AsSpan(0, _start), item.Insert, text.AsSpan(caret));
        box.CaretIndex = _start + item.Caret;
        _accepting = false;
        if (item.Reopens) Open(box); // infra. → its items → their fields
        else Close();
    }

    static void Close()
    {
        _flyout?.Hide();
        _target = null;
    }

    static void EnsureFlyout()
    {
        if (_flyout is not null) return;
        _list = new ListBox
        {
            Focusable = false,
            MaxHeight = 280,
            MinWidth = 260,
            ItemTemplate = new FuncDataTemplate<CompletionItem>((item, _) =>
            {
                var doc = new TextBlock { Text = item?.Doc ?? "", Theme = AppThemes.Get("HintTextTheme"), Margin = new Thickness(24, 0, 0, 0) };
                DockPanel.SetDock(doc, Avalonia.Controls.Dock.Right);
                return new DockPanel { Children = { doc, new TextBlock { Text = item?.Label ?? "", VerticalAlignment = VerticalAlignment.Center } } };
            }),
        };
        _list.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: CompletionItem item }) Accept(item);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Transient: stays open while typing, light-dismisses on clicks elsewhere; the text box keeps focus.
        _flyout = new Flyout { Content = _list, Placement = PlacementMode.BottomEdgeAlignedLeft, ShowMode = FlyoutShowMode.Transient };
        _flyout.Closed += (_, _) => _target = null;
    }
}
