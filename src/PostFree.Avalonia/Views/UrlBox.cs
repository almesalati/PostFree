using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using PostFree.Core.Import;

namespace PostFree.Desktop.Views;

/// <summary>
/// The URL field of request, WebSocket and gRPC tabs: monospace, <c>{{variables}}</c> highlighted (<see cref="VariableHighlight"/>).
/// Pasting a curl command runs <see cref="CurlCommand"/> instead of inserting the text.
/// </summary>
public sealed class UrlBox : TextBox
{
    public static readonly StyledProperty<ICommand?> CurlCommandProperty = AvaloniaProperty.Register<UrlBox, ICommand?>(nameof(CurlCommand));

    bool _pasting;

    // FluentAvalonia's TextBox template and styles.
    protected override Type StyleKeyOverride => typeof(TextBox);

    public UrlBox()
    {
        this.Bind(FontFamilyProperty, this.GetResourceObservable("MonoFont"));
        VariableHighlight.SetIsEnabled(this, true);
        AddHandler(PastingFromClipboardEvent, OnPaste);
        Avalonia.Automation.AutomationProperties.SetName(this, "URL"); // screen readers; the placeholder is only an example
    }

    public ICommand? CurlCommand
    {
        get => GetValue(CurlCommandProperty);
        set => SetValue(CurlCommandProperty, value);
    }

    void OnPaste(object? sender, RoutedEventArgs e)
    {
        if (_pasting || CurlCommand is null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        e.Handled = true; // the clipboard is async: read it first, then run the command or paste normally
        _ = PasteAsync(clipboard);
    }

    async Task PasteAsync(IClipboard clipboard)
    {
        var text = await clipboard.TryGetTextAsync();
        if (text is not null && CurlConverter.LooksLikeCurl(text) && CurlCommand is { } command)
        {
            if (command.CanExecute(text)) command.Execute(text);
            return;
        }
        _pasting = true;
        try { Paste(); }
        finally { _pasting = false; }
    }
}
