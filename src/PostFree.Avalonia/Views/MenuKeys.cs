using Avalonia.Controls;
using Avalonia.Input;

namespace PostFree.Desktop.Views;

/// <summary>
/// Shows a list's own keys on its context menu, as the sidebar's menus do: <c>MenuKeys.Hint(menu, ("Rename", "F2"), ("Delete", "Delete"))</c>
/// sets the keys of the first top-level entry whose header starts with each word.
/// </summary>
public static class MenuKeys
{
    public static ContextMenu Hint(ContextMenu menu, params (string Header, string Gesture)[] keys)
    {
        foreach (var (header, gesture) in keys)
            if (menu.Items.OfType<MenuItem>().FirstOrDefault(i => i.Header is string h && h.StartsWith(header, StringComparison.Ordinal)) is { } item)
                item.InputGesture = KeyGesture.Parse(gesture);
        return menu;
    }
}
