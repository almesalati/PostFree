using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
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

    /// <summary>The step under the pointer (hit-tested: the pressed row keeps pointer capture, so e.Source is no help).</summary>
    static ScriptStepViewModel? RowAt(ListBox? list, PointerEventArgs e) =>
        list?.InputHitTest(e.GetPosition(list)) is Visual hit && hit.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: ScriptStepViewModel step }
            ? step : null;
}
