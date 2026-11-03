using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // shows a main window and sets the static AppSettings.Current
public sealed class VariableCompletionTests
{
    static async Task Settle()
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    [Fact]
    public Task Url_box_completes_variables_on_ctrl_space_and_after_braces() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-varcomplete-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Vars");
            var store = new WorkspaceStore(root);
            created.Info.Globals = [new() { Key = "tokenValue", Value = "abc" }];
            store.SaveInfo(created.Info);
            store.CreateRequest(store.CreateCollection(created, "C"), "R");
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var main = new MainViewModel(settings, new ServerSession(settings));
            var window = new MainWindow(main, settings) { Width = 1200, Height = 800 };
            window.Show();
            await main.OpenRecentCommand.ExecuteAsync(root);
            var ws = main.Workspace!;
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            await Settle();
            var url = window.GetVisualDescendants().OfType<UrlBox>().First(b => b.IsEffectivelyVisible);
            url.Focus();
            url.Text = "https://x/";
            url.CaretIndex = url.Text.Length;

            // {{ then a few letters, Enter: the name and its closing braces, the caret after them.
            window.KeyTextInput("{");
            window.KeyTextInput("{");
            window.KeyTextInput("t");
            window.KeyTextInput("o");
            await Settle();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Settle();
            Assert.Equal("https://x/{{tokenValue}}", url.Text);
            Assert.Equal(url.Text.Length, url.CaretIndex);

            // Ctrl+Space outside braces inserts a whole {{name}}.
            url.Text += "/";
            url.CaretIndex = url.Text.Length;
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.Control);
            await Settle();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Settle();
            Assert.StartsWith("https://x/{{tokenValue}}/{{", url.Text);
            Assert.EndsWith("}}", url.Text);
            ws.SelectedTab!.Save(); // closing asks nothing
            await Settle();
            await ws.FlushOnExit();
            window.Close();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    });
}
