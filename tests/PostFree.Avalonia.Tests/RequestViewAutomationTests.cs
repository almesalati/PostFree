using System.Text;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Screen readers in the request editor and response viewer: every button, toggle, text box and combo box in view has a name,
/// and the response's empty, failed and cancelled states read as such.
/// </summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class RequestViewAutomationTests
{
    static async Task Settle(int frames = 8)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>Visible interactive controls under <paramref name="root"/> whose automation name is empty, by type and nearest named ancestor.</summary>
    static List<string> Unnamed(Control root) =>
    [
        .. root.GetVisualDescendants().OfType<Control>()
            .Where(c => c is Button or ToggleButton or TextBox or ComboBox && c.IsEffectivelyVisible && c.Bounds.Width > 0)
            .Where(c => c.TemplatedParent is null or KeyValueGrid) // parts of a control's own template are named by the control
            .Where(c => string.IsNullOrWhiteSpace(ControlAutomationPeer.CreatePeerForElement(c).GetName()))
            .Select(c => $"{c.GetType().Name} {(c as TextBox)?.PlaceholderText} in {Where(c)}"),
    ];

    static string Where(Control c) => string.Join("/", c.GetVisualAncestors().OfType<Control>()
        .Where(a => a.Name is { Length: > 0 } && !a.Name.StartsWith("PART_", StringComparison.Ordinal)).Select(a => a.Name).Take(3));

    [Fact]
    public Task Request_and_response_controls_have_names() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-a11y-" + Guid.NewGuid().ToString("N"));
        var ws0 = WorkspaceStore.Create(root, "A11y");
        var store = new WorkspaceStore(root);
        var request = store.CreateRequest(store.CreateCollection(ws0, "Api"), "Get user");
        request.Url = "http://127.0.0.1:9/users?page=1";
        request.Headers = [new() { Key = "Accept", Value = "application/json" }];
        store.Save(request);
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(vm, settings) { Width = 1400, Height = 900 };
        window.Show();
        try
        {
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            await Settle(12);
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            var view = window.GetVisualDescendants().OfType<RequestView>().Single(v => v.DataContext == tab);

            Assert.Empty(Unnamed(view)); // the empty response state
            var body = Encoding.UTF8.GetBytes("""{"id":1}""");
            var ok = new ResponseData(200, "OK", [new("Content-Type", "application/json"), new("Set-Cookie", "a=1")], body, TimeSpan.FromMilliseconds(1500), "application/json");
            tab.Response = new ResponseViewModel(ok, null, [new PostFree.Core.Scripting.TestResult("ok", true, null)], ["hi"]);
            await Settle(12);
            Assert.Equal("1.50 s", tab.Response.Time);
            foreach (var section in new[] { ResponseViewModel.BodySection, ResponseViewModel.HeadersSection, ResponseViewModel.CookiesSection,
                         ResponseViewModel.TestsSection, ResponseViewModel.ConsoleSection })
            {
                tab.Response.Section = section;
                await Settle();
                Assert.Empty(Unnamed(view));
            }
            List<string> missing = [];
            foreach (var sub in new[] { RequestTabViewModel.ParamsTab, RequestTabViewModel.HeadersTab, RequestTabViewModel.BodyTab, RequestTabViewModel.AuthTab,
                         RequestTabViewModel.ScriptsTab, RequestTabViewModel.SettingsTab })
            {
                tab.SubTab = sub;
                await Settle();
                missing.AddRange(Unnamed(view).Select(u => $"sub tab {sub}: {u}"));
            }
            Assert.Empty(missing);

            // Failed and cancelled sends: no body editor, a message saying why; a cancel isn't shown as an error.
            var failed = new ResponseViewModel(new RunResult(tab.ItemModel, null, [], [], "No connection could be made."));
            Assert.Equal(("Error", true, "No response"), (failed.StatusText, failed.IsFailed, failed.NoBodyTitle));
            var cancelled = new ResponseViewModel(new RunResult(tab.ItemModel, null, [], [], RequestRunner.CancelledMessage));
            Assert.Equal(("Cancelled", false, true, null), (cancelled.StatusText, cancelled.IsFailed, cancelled.IsCancelled, cancelled.StatusTone));
            Assert.Contains("cancelled", cancelled.NoBodyHint, StringComparison.Ordinal);
            var empty = new ResponseViewModel(ok with { StatusCode = 204, ReasonPhrase = "No Content", Body = [] }, null, [], []);
            Assert.Equal("Empty body", empty.NoBodyTitle);
            Assert.Null(tab.Response.NoBodyTitle);
            tab.Response = cancelled;
            await Settle(12);
            Assert.Empty(Unnamed(view));
        }
        finally
        {
            await vm.Workspace!.FlushOnExit();
            window.Close();
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
