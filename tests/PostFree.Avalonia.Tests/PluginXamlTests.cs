using System.Runtime.Loader;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using PostFree.Core.Plugins;
using PostFree.Core.Tests;

namespace PostFree.Desktop.Tests;

/// <summary>A plugin's compiled XAML and avares:// resources, with the plugin in its own load context as in a real run.</summary>
[Collection(PluginTestCollection.Name)]
public sealed class PluginXamlTests : IDisposable
{
    const string Contributions = """{ "panes": [{ "id": "pane", "title": "XAML pane" }], "commands": [{ "id": "assets", "title": "Tools/Assets" }] }""";

    readonly PluginTestFolder _folder = new();
    readonly RecordingBridge _bridge = new();
    readonly string _id = "com.example.x" + Guid.NewGuid().ToString("N");

    public void Dispose() => _folder.Dispose();

    async Task<PluginRuntime> Start()
    {
        var catalog = new PluginCatalog(_folder.Root);
        var installed = await catalog.InstallAsync(PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: _id, entryType: "XamlPlugin", contributions: Contributions)));
        Assert.True(installed.IsValid, string.Join("; ", installed.Errors));
        return new PluginRuntime(catalog, await catalog.StartupAsync(), _bridge);
    }

    [Fact]
    public Task Compiled_xaml_and_avares_resources_load_from_the_plugin_context() => Sta.Run(async () =>
    {
        var runtime = await Start();
        var activation = await runtime.ActivateAsync(_id);
        Assert.True(activation.Succeeded, activation.Fault);

        var view = Assert.IsAssignableFrom<UserControl>(activation.Panes["pane"]());
        Assert.Equal("plugin:" + _id, AssemblyLoadContext.GetLoadContext(view.GetType().Assembly)!.Name);

        var window = new Window { Width = 400, Height = 300, Content = view };
        window.Show();
        await Sta.Idle();

        var named = view.GetVisualDescendants().OfType<Control>().Where(c => c.Name is not null).DistinctBy(c => c.Name).ToDictionary(c => c.Name!);
        Assert.Equal("from a compiled binding", ((TextBlock)named["Bound"]).Text);
        var fromResource = (TextBlock)named["FromResource"];
        Assert.Equal("from a plugin resource dictionary", fromResource.Text);
        Assert.Equal("styled by the plugin", fromResource.Tag);
        Assert.NotNull(fromResource.Foreground);
        Assert.NotNull(((TextBlock)named["FromHost"]).Foreground);
        var picture = (Bitmap)((Image)named["Picture"]).Source!;
        Assert.Equal(4, picture.PixelSize.Width);
        Assert.Equal("XamlChild", named["Child"].GetType().Name);
        Assert.Equal("plugin:" + _id, AssemblyLoadContext.GetLoadContext(named["Child"].GetType().Assembly)!.Name);
        window.Close();
    });

    [Fact]
    public Task Avares_uris_resolve_at_run_time_too() => Sta.Run(async () =>
    {
        var runtime = await Start();
        var activation = await runtime.ActivateAsync(_id);
        var result = await runtime.InvokeAsync(_id, "command assets", TimeSpan.FromSeconds(10), activation.Commands["assets"]);
        Assert.True(result.Succeeded, result.Error);
        var notice = Assert.Single(_bridge.Notices);
        Assert.Contains("4x4|ResourceDictionary|/Assets/dot.png", notice);
    });

    /// <summary>The documented limit: avares:// names an assembly by its simple name, process-wide, so plugins need distinct assembly names.</summary>
    [Fact]
    public Task An_avares_uri_finds_one_assembly_even_with_two_contexts_of_that_name() => Sta.Run(async () =>
    {
        var runtime = await Start();
        var first = await runtime.ActivateAsync(_id);
        Assert.True(first.Succeeded, first.Fault);
        var other = "com.example.x" + Guid.NewGuid().ToString("N");
        var catalog = new PluginCatalog(_folder.Root);
        await catalog.InstallAsync(PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: other, entryType: "XamlPlugin", contributions: Contributions)));
        var second = await new PluginRuntime(catalog, await catalog.StartupAsync(), _bridge).ActivateAsync(other);
        Assert.True(second.Succeeded, second.Fault);

        var uri = new Uri("avares://PostFree.Plugins.TestPlugin/Assets/dot.png");
        var found = AssetLoader.GetAssembly(uri);
        Assert.Same(found, AssetLoader.GetAssembly(uri));
        Assert.StartsWith("plugin:", AssemblyLoadContext.GetLoadContext(found!)!.Name);
        Assert.NotEqual("plugin:" + other, AssemblyLoadContext.GetLoadContext(found!)!.Name);
    });
}
