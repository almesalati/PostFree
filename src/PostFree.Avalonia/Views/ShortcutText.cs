using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.LogicalTree;

namespace PostFree.Desktop.Views;

/// <summary>
/// The shared shortcut table says "Ctrl"; on macOS the same shortcuts use Cmd. Shown text says "Cmd" there, and view-level
/// KeyBindings written as "Ctrl+…" in XAML are rebound to Cmd.
/// </summary>
public static class ShortcutText
{
    /// <summary>"Ctrl+Shift+P" → "Cmd+Shift+P" on macOS; unchanged elsewhere.</summary>
    public static string Display(string keys) =>
        OperatingSystem.IsMacOS() ? keys.Replace("Ctrl+", "Cmd+", StringComparison.Ordinal) : keys;

    /// <summary><c>Text="{Binding Keys, Converter={x:Static views:ShortcutText.Converter}}"</c>.</summary>
    public static IValueConverter Converter { get; } = new FuncValueConverter<string?, string>(s => Display(s ?? ""));

    /// <summary>
    /// Call after InitializeComponent: on macOS, Ctrl in <paramref name="root"/>'s KeyBindings becomes Cmd, and "Ctrl+" in the
    /// tooltips and literal TextBlock hints becomes "Cmd+". Templated rows are not visited (they carry no shortcuts).
    /// </summary>
    public static void Adapt(Control root)
    {
        if (!OperatingSystem.IsMacOS()) return;
        foreach (var binding in root.KeyBindings)
            if (binding.Gesture is { } g && g.KeyModifiers.HasFlag(KeyModifiers.Control))
                binding.Gesture = new KeyGesture(g.Key, (g.KeyModifiers & ~KeyModifiers.Control) | KeyModifiers.Meta);
        foreach (var control in root.GetLogicalDescendants().OfType<Control>())
        {
            // Only literal "Ctrl+" text: tips bound through ShortcutKeys already say Cmd, and setting them would drop the binding.
            if (ToolTip.GetTip(control) is string tip && Display(tip) is var display && display != tip) ToolTip.SetTip(control, display);
            // Literal hints only: bound text is still empty here (no DataContext yet), so no binding is replaced.
            if (control is TextBlock { Text: { } text } block && text.Contains("Ctrl+", StringComparison.Ordinal)) block.Text = Display(text);
        }
    }
}
