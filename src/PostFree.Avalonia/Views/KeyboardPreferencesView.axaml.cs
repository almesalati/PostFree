using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Preferences → Keyboard tab. Brings its own view-model unless the host sets one. While a row records, the next key chord
/// (a lone modifier keeps waiting) goes to <see cref="KeyboardPreferencesViewModel.Capture"/>; Esc cancels.
/// </summary>
public partial class KeyboardPreferencesView : UserControl
{
    public KeyboardPreferencesView()
    {
        InitializeComponent();
        DataContext = new KeyboardPreferencesViewModel();
        // Tunnel: ahead of the focused Record button, the window's Esc and any key bindings.
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    KeyboardPreferencesViewModel? Vm => DataContext as KeyboardPreferencesViewModel;

    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { Recording: not null } vm) return;
        e.Handled = true;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) vm.CancelRecording();
        else if (ShortcutKeys.Format(e.Key, e.KeyModifiers) is { } chord) vm.Capture(chord);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Vm?.CancelRecording();
    }
}
