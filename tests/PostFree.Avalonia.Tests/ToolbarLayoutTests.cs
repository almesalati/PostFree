using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class ToolbarLayoutTests
{
    /// <summary>The toolbar's left buttons never reach the right group (environment box, icons), shrinking and growing again.</summary>
    [Fact]
    public Task Toolbar_groups_never_overlap() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-toolbar-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ws = WorkspaceStore.Create(root, "Runtime Smoke");
            new WorkspaceStore(root).CreateEnvironment(ws, "Staging environment with a very long name");
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            var window = new MainWindow(vm, settings) { Width = 1600, Height = 600 };
            window.Show();
            await vm.OpenRecentCommand.ExecuteAsync(root);
            vm.Workspace!.SelectedEnvironment = vm.Workspace.EnvironmentOptions[^1];
            var toolbar = window.GetVisualDescendants().OfType<ShellToolbar>().Single();

            foreach (var width in new[] { 1600, 1030, 700, 1030, 1600 })
            {
                window.Width = width;
                await Sta.Idle(50);
                var left = Edges(toolbar, "LeftGroup").Max(r => r.Right);
                var right = Edges(toolbar, "RightGroup").Min(r => r.Left);
                Assert.True(left <= right, $"{width}px: left group ends at {left}, right group starts at {right}");
            }
            Assert.DoesNotContain("narrow", toolbar.Classes); // grew back to the wide layout
            window.Close();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // git object files are read-only
        }
    });

    static IEnumerable<Rect> Edges(ShellToolbar toolbar, string group) =>
        toolbar.FindControl<Panel>(group)!.GetVisualDescendants().OfType<Control>().Where(c => c is Button or ComboBox && c.IsEffectivelyVisible)
            .Select(c => new Rect(c.TranslatePoint(default, toolbar)!.Value, c.Bounds.Size));
}
