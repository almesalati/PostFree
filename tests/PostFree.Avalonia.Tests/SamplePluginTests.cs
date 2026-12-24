using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.VisualTree;
using PostFree.Core.Plugins;
using PostFree.Desktop.ViewModels;
using PostFree.Plugins;

namespace PostFree.Desktop.Tests;

/// <summary>The sample plugin as an author gets it: the package its build target writes, with every contribution kind working through a real load context.</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class SamplePluginTests : IDisposable
{
    const string Id = "com.example.sample";

    readonly PluginShellKit _kit = new();

    public void Dispose() => _kit.Dispose();

    static string Package()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "PostFree.slnx"))) directory = directory.Parent;
        return Path.Combine(directory.FullName, "artifacts", "plugins", "PostFree.Plugins.Sample-1.0.0.pfplugin");
    }

    [Fact]
    public Task The_package_declares_and_serves_every_contribution_kind() => Sta.Run(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var inspection = await PluginPackage.InspectAsync(Package(), ct: ct);
        Assert.True(inspection.IsValid, string.Join("; ", inspection.Errors));
        var declared = inspection.Manifest!.Contributions;
        Assert.All<int>([declared.StatusBarItems.Count, declared.RequestMenuItems.Count, declared.ResponseViewers.Count, declared.Commands.Count, declared.Panes.Count, declared.Documents.Count, declared.OptionsPages.Count, declared.HostActions.Count, declared.RequestHooks.Count, declared.Importers.Count, declared.McpTools.Count], count => Assert.Equal(1, count));

        var installed = await new PluginCatalog(_kit.Root).InstallAsync(Package(), ct);
        Assert.True(installed.IsValid, string.Join("; ", installed.Errors));
        // The app supplies these: a copy in the package would be a sign the references are wrong.
        var files = Directory.GetFiles(Path.Combine(_kit.Root, Id, "1.0.0")).Select(Path.GetFileName).ToList();
        Assert.Contains("PostFree.Plugins.Sample.dll", files);
        Assert.DoesNotContain(files, f => f!.StartsWith("Avalonia", StringComparison.Ordinal) || f.StartsWith("CommunityToolkit", StringComparison.Ordinal) || f == "PostFree.Plugins.Abstractions.dll");

        var service = await _kit.StartAsync();
        var activation = await service.Runtime.ActivateAsync(Id, ct);
        Assert.True(activation.Succeeded, activation.Fault);
        Assert.Empty(activation.Errors);

        var request = new PluginRequest { Method = "GET", Url = "http://localhost/", Headers = [new("Accept", "*/*")] };
        var sent = await activation.RequestHooks["add-header"].BeforeSendAsync(request, ct);
        Assert.Equal([new("Accept", "*/*"), new("X-PostFree-Sample", "1")], sent!.Headers);

        var list = Path.Combine(_kit.Folder, "list.pfsample");
        await File.WriteAllLinesAsync(list, ["GET https://example.com/one", "", "POST https://example.com/two"], ct);
        var imported = await activation.Importers["request-list"].ImportAsync(new() { FilePath = list }, ct);
        Assert.Equal("list", imported.Collections.Single().Name);
        Assert.Equal(["GET", "POST"], imported.Collections.Single().Requests.Select(r => r.Method));
        await File.WriteAllTextAsync(list, "not a request line at all", ct);
        await Assert.ThrowsAsync<FormatException>(() => activation.Importers["request-list"].ImportAsync(new() { FilePath = list }, ct));

        // Compiled XAML from the plugin's assembly, and the setting saved where the contract says.
        var pane = Assert.IsAssignableFrom<Control>(activation.Panes["pane"]());
        var options = Assert.IsAssignableFrom<Control>(activation.OptionsPages["options"]());
        var window = new Window { Content = new StackPanel { Children = { pane, options } } };
        window.Show();
        await PluginShellKit.Settle();
        Assert.Contains(pane.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Hello from the sample plugin");
        var greeting = options.GetVisualDescendants().OfType<TextBox>().Single();
        greeting.Text = "Changed";
        options.GetVisualDescendants().OfType<Button>().Single().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await PluginShellKit.Until(() => File.Exists(Path.Combine(service.Catalog.DataFolder(Id), "greeting.txt")), "the setting to be saved");
        Assert.Equal("Changed", await File.ReadAllTextAsync(Path.Combine(service.Catalog.DataFolder(Id), "greeting.txt"), ct));
        Assert.Contains(pane.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Changed");
        window.Close();
    });

    [Fact]
    public Task The_first_toast_of_a_session_is_shown() => Sta.Run(async () =>
    {
        // The crash message and the safe-mode notice are the first toast of their session, so a manager that drops it hides them.
        var window = new Window();
        window.Show();
        await PluginShellKit.Settle();
        Ui.CreateNotifications(window).Show(new Notification("Title", "The message", NotificationType.Error));
        await PluginShellKit.Settle();
        Assert.Contains(window.GetVisualDescendants().OfType<NotificationCard>(), c => c.Content is Notification { Message: "The message" });
        window.Close();
    });
}
