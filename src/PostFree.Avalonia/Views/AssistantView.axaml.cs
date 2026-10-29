using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The Assistant tab (<see cref="AssistantViewModel"/>): Ctrl+Enter sends, and the conversation follows the newest message.</summary>
public partial class AssistantView : UserControl
{
    public static readonly IValueConverter ProviderName = new FuncValueConverter<Core.Assistant.AssistantProvider, string>(p => p switch
    {
        Core.Assistant.AssistantProvider.Anthropic => "Anthropic Messages API",
        _ => "OpenAI-compatible",
    });

    public static readonly IValueConverter UserWeight = new FuncValueConverter<bool, FontWeight>(user => user ? FontWeight.SemiBold : FontWeight.Normal);

    AssistantViewModel? _vm;

    public AssistantView()
    {
        InitializeComponent();
        // Tunnel: the message box takes Enter for new lines, so Ctrl+Enter is caught before it.
        FirstField.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Control) || _vm is not { IsBusy: false } vm) return;
            vm.SendCommand.Execute(null);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.Messages.CollectionChanged -= OnMessages;
        _vm = DataContext as AssistantViewModel;
        if (_vm is not null) _vm.Messages.CollectionChanged += OnMessages;
    }

    void OnMessages(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _vm is { Messages.Count: > 0 } vm) List.ScrollIntoView(vm.Messages.Count - 1);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_vm is not null) _vm.Messages.CollectionChanged -= OnMessages;
        _vm = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_vm is null && DataContext is AssistantViewModel vm) (_vm = vm).Messages.CollectionChanged += OnMessages;
    }
}
