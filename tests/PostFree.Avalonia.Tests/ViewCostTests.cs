using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Guards what a rebuilt request tab costs in styling: every style whose selector ends in a class is attached to every control of
/// that type (with an activator and its DynamicResource setters), set or not, which is why the design system is control themes
/// (Themes/Controls.axaml). A new app-wide class style on TextBlock, Border, Button, … shows here as hundreds of style instances.
/// </summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class ViewCostTests
{
    // Internals: the style instances are frames of each control's value store (Avalonia 12).
    static readonly FieldInfo Values = typeof(AvaloniaObject).GetField("_values", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("AvaloniaObject._values not found: update the style-instance count for this Avalonia version");
    static readonly FieldInfo Frames = Values.FieldType.GetField("_frames", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("ValueStore._frames not found: update the style-instance count for this Avalonia version");
    static readonly Type StyleInstance = typeof(Style).Assembly.GetType("Avalonia.Styling.StyleInstance")
        ?? throw new InvalidOperationException("StyleInstance not found: update the style-instance count for this Avalonia version");

    static int StyleInstances(Visual v) =>
        Values.GetValue(v) is { } store && Frames.GetValue(store) is IList frames ? frames.Cast<object>().Count(StyleInstance.IsInstanceOfType) : 0;

    static async Task Settle(int frames = 10)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    [Fact]
    public Task Request_tab_view_style_instances_stay_under_the_ceiling() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-viewcost-" + Guid.NewGuid().ToString("N"));
        var store = new WorkspaceStore(root);
        var col = store.CreateCollection(WorkspaceStore.Create(root, "Cost"), "Collection");
        var request = store.CreateRequest(store.CreateFolder(col, "Folder"), "Request");
        request.Url = "http://127.0.0.1:1/users?page=1";
        request.Headers = [new() { Key = "Accept", Value = "application/json" }];
        store.Save(request);
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        await vm.OpenRecentCommand.ExecuteAsync(root);
        vm.Workspace!.Open(vm.Workspace.Workspace.AllItems().OfType<RequestItem>().Single());
        var tab = (RequestTabViewModel)vm.Workspace.SelectedTab!;

        var view = new RequestView { DataContext = tab };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        await Settle();
        var visuals = view.GetVisualDescendants().Prepend(view).ToList();
        var styles = visuals.Sum(StyleInstances);
        // The view's own TextBlocks and Borders (not template parts): a theme at most; one more class style shows as +1 each.
        var perText = visuals.Where(v => (v.GetType() == typeof(TextBlock) || v.GetType() == typeof(Border)) && v.TemplatedParent is null)
            .Select(StyleInstances).ToList();
        window.Close();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        // Measured with themes: ~800 instances over ~470 visuals, ~0.4 per own TextBlock / Border; with the old class
        // styles it was ~6,200 and ~37 each. Ceilings leave room for ordinary growth, not for a class style on a common type.
        Assert.True(visuals.Count > 300, $"the request tab didn't build ({visuals.Count} visuals)");
        Assert.True(styles < 1100, $"request tab: {styles} style instances over {visuals.Count} visuals (ceiling 1100): a new class style on a common type?");
        Assert.True(perText.Average() < 1, $"TextBlock / Border: {perText.Average():0.00} style instances each (ceiling 1): a new class style on them?");
    });
}
