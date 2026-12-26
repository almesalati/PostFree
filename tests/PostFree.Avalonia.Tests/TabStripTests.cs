using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dock.Avalonia.Controls;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>The document tab strip and the breadcrumb row under it, in the real window.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class TabStripTests
{
    static async Task Settle(int frames = 20)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(15);
        }
    }

    static Task Run(Func<MainWindow, WorkspaceViewModel, Task> test) => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var store = new WorkspaceStore(root);
        var bank = store.CreateCollection(store.Load(), "Bank");
        var deep = store.CreateFolder(store.CreateFolder(store.CreateFolder(bank, "Main API"), "Teller"), "AVeryLongControllerNameThatNeverFitsInOneRow");
        var auth = store.CreateFolder(bank, "Auth");
        foreach (var (folder, name) in ((Folder, string)[])[(deep, "Login"), (auth, "Login"), (deep, "Revoke cheque book printing"), (auth, "Get public key"), (auth, "Get the certified cheques of a branch"), (auth, "Refresh token")])
        {
            var r = store.CreateRequest(folder, name);
            r.Description = "`PUT /revoke/{id}` **now**\nmore";
            store.Save(r);
        }
        var (window, _, ws) = await Open(root);
        try
        {
            foreach (var r in ws.Workspace.AllItems().OfType<RequestItem>().Where(r => r.Collection.Name == "Bank").ToList()) ws.Open(r);
            await Settle();
            await test(window, ws);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task The_selected_tab_stays_in_sight_and_tabs_of_one_name_show_their_folder() => Run(async (window, ws) =>
    {
        Assert.Equal(["Auth", "AVeryLongControllerNameThatNeverFitsInOneRow"], ws.Tabs.Where(t => t.Title == "Login").Select(t => t.TitleHint).Order());
        Assert.All(ws.Tabs.Where(t => t.Title != "Login"), t => Assert.Equal("", t.TitleHint));

        var strip = window.GetVisualDescendants().OfType<DocumentTabStrip>().First();
        var scroll = strip.GetVisualDescendants().OfType<ScrollViewer>().First();
        void InSight()
        {
            var item = strip.ContainerFromIndex(strip.SelectedIndex)!;
            Assert.InRange(item.Bounds.Left, scroll.Offset.X - 1, double.MaxValue);
            Assert.InRange(item.Bounds.Right, 0, scroll.Offset.X + scroll.Viewport.Width + 1);
        }
        foreach (var width in (int[])[1400, 900])
        {
            window.Width = width;
            await Settle();
            InSight();
            foreach (var tab in ws.Tabs.Reverse().ToList())
            {
                ws.SelectedTab = tab;
                await Settle();
                InSight();
            }
        }

        await ws.CloseTabAsync(ws.Tabs.First(t => t.Title == "Login"));
        Assert.Equal("", ws.Tabs.Single(t => t.Title == "Login").TitleHint);
    });

    [Fact]
    public Task A_narrow_breadcrumb_folds_the_middle_folders_and_never_overlaps() => Run(async (window, ws) =>
    {
        ws.SelectedTab = ws.Tabs.Single(t => t.Title.StartsWith("Revoke", StringComparison.Ordinal));
        foreach (var width in (int[])[1900, 1200, 900, 700])
        {
            window.Width = width;
            await Settle();
            var row = window.GetVisualDescendants().OfType<BreadcrumbPanel>().Single(p => p.IsEffectivelyVisible);
            if (width == 1900) Assert.Equal(["Bank", "Main API", "Teller", "AVeryLongControllerNameThatNeverFitsInOneRow"], row.ShownNames);
            if (width == 900) Assert.DoesNotContain("Main API", row.ShownNames);
            var on = row.Children.Where(c => c.Bounds.Y >= 0).OrderBy(c => c.Bounds.X).ToList();
            foreach (var (left, right) in on.Zip(on.Skip(1))) Assert.InRange(right.Bounds.Left, left.Bounds.Right - 1, double.MaxValue);
            Assert.InRange(on[^1].Bounds.Right, 0, row.Bounds.Width + 1);
        }
    });

    [Theory]
    [InlineData("`PUT /revoke/{id}` **now**\nmore", "PUT /revoke/{id} now")]
    [InlineData("\n## Title [docs](https://x.example)", "Title docs")]
    [InlineData("a * b_c_d", "a * b_c_d")]
    [InlineData(null, "")]
    public void A_description_shows_as_one_plain_line(string? text, string expected) =>
        Assert.Equal(expected, RequestBreadcrumb.PlainLine.Convert(text, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
}
