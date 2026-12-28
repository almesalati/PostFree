using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>The runner window: its own environment, why a test failed, and the way to the request.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class CollectionRunnerWindowTests
{
    [Fact]
    public Task The_picked_environment_is_used_and_a_row_opens_its_request() => Sta.Run(async () =>
    {
        using var server = new PluginHooksTests.Recorder();
        var (root, _) = Generate();
        var store = new WorkspaceStore(root);
        var request = store.CreateRequest(store.CreateCollection(store.Load(), "Api"), "Ping");
        (request.Method, request.Url) = ("GET", server.Url + "/{{where}}");
        request.Scripts.Test = "pf.test('is teapot', () => pf.expect(pf.response.code).to.equal(418));";
        store.Save(request);
        var (window, _, ws) = await Open(root);
        CollectionRunnerWindow? runnerWindow = null;
        try
        {
            ws.AddEnvironment("Staging", "", null, [new() { Key = "where", Value = "staging" }]);
            ws.AddEnvironment("Prod", "", null, [new() { Key = "where", Value = "prod" }]);
            var prod = ws.Workspace.Environments.Single(e => e.Name == "Prod");
            ws.SetActiveEnvironment(prod);
            var runner = new CollectionRunnerViewModel(ws, ws.Workspace.Collections.Single(c => c.Name == "Api"));
            runnerWindow = new CollectionRunnerWindow { DataContext = runner };
            runnerWindow.Show();
            await Settle(4);
            var picker = runnerWindow.GetVisualDescendants().OfType<ComboBox>().Single();
            Assert.Same(prod, picker.SelectedItem); // follows the active one until another is picked

            picker.SelectedItem = runner.Environments.Single(e => e.Name == "Staging");
            await runner.RunCommand.ExecuteAsync(null);
            Assert.EndsWith("/staging", server.Requests.Last().Path);
            picker.SelectedItem = WorkspaceViewModel.NoEnvironment;
            await runner.RunCommand.ExecuteAsync(null);
            Assert.DoesNotContain("prod", server.Requests.Last().Path, StringComparison.Ordinal);
            Assert.Same(prod, ws.ActiveEnvironment);

            var row = Assert.Single(runner.Results);
            Assert.Equal((1, null), (row.Failed, row.Error));
            Assert.StartsWith("is teapot", row.Problem, StringComparison.Ordinal);

            await Settle(4);
            var list = runnerWindow.GetVisualDescendants().OfType<RunResultList>().Single();
            list.SelectRow(0);
            list.Focus();
            runnerWindow.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.Equal(request.Id, Assert.IsType<RequestTabViewModel>(ws.SelectedTab).ItemModel.Id);
            Assert.False(runner.IsRunning); // Enter on the list doesn't start a run
            if (Environment.GetEnvironmentVariable("PF_RUNNER_SHOT") is { } shot) { using var frame = runnerWindow.CaptureRenderedFrame()!; frame.Save(shot, new Avalonia.Media.Imaging.PngBitmapEncoderOptions()); }
        }
        finally
        {
            runnerWindow?.Close();
            Close(window, root);
        }
    });
}
