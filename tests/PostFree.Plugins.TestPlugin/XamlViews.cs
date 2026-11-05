using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace PostFree.Plugins.TestPlugin;

public sealed class XamlViewModel
{
    public string Text { get; init; } = "from a compiled binding";
}

public sealed partial class XamlChild : UserControl
{
    public XamlChild() => InitializeComponent();
}

/// <summary>A view from compiled XAML in the plugin's assembly, loaded from the plugin's load context.</summary>
public sealed partial class XamlView : UserControl
{
    public XamlView()
    {
        DataContext = new XamlViewModel();
        InitializeComponent();
    }

    /// <summary>What code in the plugin gets from avares:// at run time, with the URI resolved by Avalonia rather than compiled in.</summary>
    public static string RuntimeAssets()
    {
        using var stream = AssetLoader.Open(new Uri("avares://PostFree.Plugins.TestPlugin/Assets/dot.png"));
        using var bitmap = new Bitmap(stream);
        var loaded = AvaloniaXamlLoader.Load(new Uri("avares://PostFree.Plugins.TestPlugin/XamlResources.axaml"));
        var assets = AssetLoader.GetAssets(new Uri("avares://PostFree.Plugins.TestPlugin/Assets"), null).Select(u => u.AbsolutePath);
        return $"{bitmap.PixelSize.Width}x{bitmap.PixelSize.Height}|{loaded.GetType().Name}|{string.Join(',', assets)}";
    }
}

/// <summary>A well-behaved plugin for the shell: every contribution kind with real controls, and notices that say what ran.</summary>
public sealed class ShellPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.Host.ShowNotice("activated");
        context.Logger.Log(PluginLogLevel.Info, "logged while activating");
        context.RegisterCommand("say", _ =>
        {
            context.Host.ShowNotice("said");
            return Task.CompletedTask;
        });
        context.RegisterCommand("boom", _ => throw new InvalidOperationException("command failed"));
        context.RegisterCommand("hang", ct => Task.Delay(Timeout.Infinite, ct));
        context.RegisterCommand("open", ct => context.Host.OpenDocumentAsync("doc", "from a command", ct));
        context.RegisterPane("pane", () => new TextBlock { Text = "plugin pane content" });
        context.RegisterDocument("doc", request => new TextBlock { Text = "document: " + request.Argument });
        context.RegisterOptionsPage("options", () => new TextBlock { Text = "plugin options content" });
        context.RegisterHostAction("greet", (host, _) =>
        {
            context.Host.ShowNotice($"host {host.Name} {host.Address}:{host.Port} {host.User} {host.Environment} {string.Join(',', host.Labels)}");
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }
}

/// <summary>Every way a view can go wrong.</summary>
public sealed class BadViewsPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterPane("pane", () => throw new InvalidOperationException("factory exploded"));
        context.RegisterDocument("doc", _ => new object());
        context.RegisterOptionsPage("options", () => new Window());
        context.RegisterDocument("late", _ =>
        {
            var view = new TextBlock { Text = "throws after it attaches" };
            view.AttachedToVisualTree += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(ThrowOnTheUiThread);
            return view;
        });
        return Task.CompletedTask;
    }

    static void ThrowOnTheUiThread() => throw new InvalidOperationException("handler exploded");
}

/// <summary>A document from compiled XAML that logs what it got, so a run of the real app can be checked from its log.</summary>
public sealed class XamlDocumentPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.Logger.Log(PluginLogLevel.Info, "activated");
        context.RegisterDocument("doc", _ =>
        {
            var view = new XamlView();
            context.Logger.Log(PluginLogLevel.Info, $"xaml view built, runtime assets: {XamlView.RuntimeAssets()}");
            view.AttachedToVisualTree += (_, _) => context.Logger.Log(PluginLogLevel.Info, "xaml view attached");
            return view;
        });
        return Task.CompletedTask;
    }
}

/// <summary>Registers views from compiled XAML.</summary>
public sealed class XamlPlugin : IPlugin
{
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterPane("pane", () => new XamlView());
        context.RegisterCommand("assets", _ =>
        {
            context.Host.ShowNotice(XamlView.RuntimeAssets());
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }
}
