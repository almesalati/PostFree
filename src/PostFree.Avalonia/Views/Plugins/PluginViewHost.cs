using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Plugins;
using PostFree.Desktop.ViewModels;
using PostFree.Plugins;

namespace PostFree.Desktop.Views;

/// <summary>
/// Hosts a view from a plugin: a pane, a document tab or a Preferences page. The plugin activates the first time the host is attached, which is the first
/// time it is shown, then the view factory runs here on the UI thread. Anything wrong (activation fault, factory throwing, a result that is not a control) shows a
/// message in place of the view and goes no further. An exception from the view later, on the UI thread, is <see cref="Ui.GuardAgainstPluginExceptions"/>'s.
/// </summary>
public sealed class PluginViewHost : ContentControl
{
    readonly string _pluginId, _what;
    readonly Func<PluginActivation, Func<object>?> _factory;
    readonly IKeepsPluginView? _owner;
    readonly PluginViewerChoice? _viewer;
    bool _started;

    /// <param name="pluginId">The plugin.</param>
    /// <param name="what">What this hosts, for messages: "Pane 'x'".</param>
    /// <param name="factory">Finds the view factory in the activation; null when the plugin did not register one.</param>
    public PluginViewHost(string pluginId, string what, Func<PluginActivation, Func<object>?> factory)
    {
        (_pluginId, _what, _factory) = (pluginId, what, factory);
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Content = Status(Symbol.ArrowSync, "Loading…", null);
    }

    public PluginViewHost(PluginDocumentTabViewModel tab) : this(tab.PluginId, $"Document '{tab.DocumentId}'", tab.FactoryFrom) => _owner = tab;

    public PluginViewHost(PluginViewerChoice viewer) : this(viewer.PluginId, $"Response view '{viewer.ViewerId}'", viewer.FactoryFrom) => _owner = _viewer = viewer;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_started) return;
        _started = true;
        _ = BuildAsync();
    }

    async Task BuildAsync()
    {
        // The shell dropped the tab's chrome and built it again: the plugin's view lives on with its state.
        if (_owner?.View is Control kept)
        {
            if (kept.Parent is ContentControl previous) previous.Content = null;
            Content = kept;
            return;
        }
        if (_viewer is { NeedsConfirmation: true })
        {
            Content = LargeBodyPrompt(_viewer);
            return;
        }
        await PluginService.Ready;
        if (PluginService.Current is not { } service)
        {
            Fail("Plugins are not available in this session.", null);
            return;
        }
        var name = service.NameOf(_pluginId);
        if (!service.Active.Any(p => p.Id == _pluginId))
        {
            Content = Status(Symbol.PlugDisconnected, $"{name} is not active", service.Startup.SafeMode
                ? "Plugins are off in this session (safe mode). Restart from Tools > Extensions to turn them on."
                : "The plugin behind this is disabled or no longer installed. Enable or reinstall it in Tools > Extensions, or close this tab.");
            return;
        }
        var activation = await service.Runtime.ActivateAsync(_pluginId);
        if (!activation.Succeeded)
        {
            Fail(activation.Fault!, null);
            return;
        }
        if (_factory(activation) is not { } create)
        {
            Fail($"{_what} is declared in {PluginManifest.FileName} but was not registered.", null);
            return;
        }
        if (_viewer is not null) await Ui.YieldAsync(); // "Loading…" paints first: this factory is handed a body of any size
        try
        {
            switch (create())
            {
                case TopLevel window:
                    Fail($"{_what} returned a {window.GetType().Name}, which cannot be hosted inside the app.", null);
                    break;
                case Control view:
                    Content = view;
                    if (_owner is not null) _owner.View = view;
                    break;
                case var other:
                    Fail($"{_what} returned {other?.GetType().Name ?? "nothing"}, not an Avalonia control.", null);
                    break;
            }
        }
        catch (Exception ex)
        {
            Fail($"{_what} failed: {ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    StackPanel LargeBodyPrompt(PluginViewerChoice viewer)
    {
        var panel = Status(Symbol.DocumentData, $"Large response ({viewer.BodySize})", $"{viewer.PluginName} builds this view on the UI thread, so a viewer that reads the whole body there can freeze the app until it finishes.");
        var open = new Button { Content = "Open anyway", Theme = AppThemes.Get("DialogButtonTheme"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        open.Click += (_, _) =>
        {
            viewer.Confirmed = true;
            Content = Status(Symbol.ArrowSync, "Loading…", null);
            _ = BuildAsync();
        };
        panel.Children.Add(open);
        return panel;
    }

    void Fail(string message, Exception? ex)
    {
        Content = Status(Symbol.ErrorCircle, "This view could not be shown", message);
        var service = PluginService.Current;
        var manifest = service?.ManifestOf(_pluginId);
        PluginHostBridge.Instance.Log(new PluginIdentity { Id = _pluginId, Name = manifest?.Name ?? _pluginId, Version = manifest?.Version ?? "", Publisher = manifest?.Publisher ?? "" }, PluginLogLevel.Error, message, ex);
    }

    static StackPanel Status(Symbol icon, string title, string? detail)
    {
        var panel = new StackPanel { Theme = AppThemes.Get("EmptyStateTheme"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new SymbolIcon { Symbol = icon, Theme = AppThemes.Get("EmptyStateIconTheme") });
        panel.Children.Add(new TextBlock { Text = title, Theme = AppThemes.Get("EmptyStateTitleTheme") });
        if (detail is not null) panel.Children.Add(new SelectableTextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Theme = AppThemes.Get("SelectableStateTextTheme"), Classes = { "hintText" } });
        return panel;
    }
}
