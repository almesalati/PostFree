using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The Scripts tab: a snippet goes in at the caret, a syntax error shows under the editor while typing, and a send's script error
/// marks its step and line. Also the request tab's hover card.
/// </summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class ScriptsTabTests
{
    [Fact]
    public Task Snippets_syntax_errors_and_send_errors_show_on_the_step() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-scripts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Scripts");
            var store = new WorkspaceStore(root);
            var shop = store.CreateCollection(created, "Shop");
            shop.Variables = [new KeyValue { Key = "base", Value = "https://shop.test" }];
            store.Save(shop);
            var users = store.CreateFolder(shop, "Users");
            store.Save(users);
            var list = store.CreateRequest(users, "List users");
            list.Url = "{{base}}/users";
            list.Scripts.PreRequestSteps = [new ScriptStep { Name = "Auth", Code = "const a = 1;\nmissing();" }];
            store.Save(list);
            var (main, window) = await PluginShellKit.OpenWindowAsync(root);
            var ws = main.Workspace!;
            ws.Open(list);
            await PluginShellKit.Until(() => ws.SelectedTab is RequestTabViewModel, "the request tab");
            var tab = (RequestTabViewModel)ws.SelectedTab!;

            // The hover card: name, the folders above it, the URL as written and as sent.
            var card = DockShell.TabTip(tab);
            string[] texts = [.. card.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "")];
            Assert.Contains("List users", texts);
            Assert.Contains("Shop  ›  Users", texts);
            Assert.Contains("{{base}}/users", texts);
            Assert.Contains("→ https://shop.test/users", texts);

            // A send whose pre-request step throws marks that step at the line.
            var step = tab.Scripts.PreRequest.Steps.Single();
            await tab.SendCommand.ExecuteAsync(null);
            await PluginShellKit.Until(() => step.Problem is { FromRun: true }, "the send's error on the step");
            Assert.Equal((2, "missing is not defined"), (step.Problem!.Line, step.Problem.Message));

            // Shown in the editor: the error bar, then a syntax error replaces it while typing.
            tab.SubTab = RequestTabViewModel.ScriptsTab;
            tab.Scripts.PreRequest.SelectedStep = step;
            ScriptStagesView? view = null;
            await PluginShellKit.Until(() => (view = window.GetVisualDescendants().OfType<ScriptStagesView>().FirstOrDefault(v => v.IsEffectivelyVisible)) is not null, "the Scripts tab");
            var editor = view!.FindControl<CodeEditor>("PreEditor")!;
            Assert.Same(step.Problem, ScriptProblemMark.GetProblem(editor));
            step.Code = "const a = ;";
            await PluginShellKit.Until(() => step.Problem is { FromRun: false }, "the syntax error");
            Assert.Equal((1, 11), (step.Problem!.Line, step.Problem.Column));
            Assert.StartsWith("Syntax error, line 1:", step.Problem.Text);

            // A snippet goes on a new line under the caret's (same indentation), the caret on its placeholder.
            step.Code = "if (true) {\n    const a = 1;\n}";
            await PluginShellKit.Settle(3);
            editor.CaretOffset = step.Code.IndexOf("1;", StringComparison.Ordinal);
            ScriptStagesView.Insert(editor, ScriptSnippets.All.Single(s => s.Label == "set header"));
            Assert.Equal("if (true) {\n    const a = 1;\n    pf.request.headers.upsert({ key: \"\", value: \"\" });\n}", editor.Text.ReplaceLineEndings("\n"));
            Assert.Equal(editor.Text.IndexOf("\"\", value", StringComparison.Ordinal) + 1, editor.CaretOffset);
            await PluginShellKit.Until(() => step.Problem is null, "the problem cleared once the code parses");

            tab.SaveCommand.Execute(null); // else closing asks to save it
            await ws.FlushOnExit();
            await PluginShellKit.CloseAsync(window);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
