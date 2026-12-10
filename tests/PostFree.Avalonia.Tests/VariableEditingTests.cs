using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Path variable rows follow the URL; Extract to variable saves in a scope and puts {{name}} in place; Rename everywhere rewrites
/// definitions and uses; a password-like shared value is flagged.
/// </summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class VariableEditingTests
{
    [Fact]
    public Task Path_variables_extract_and_rename() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-vared-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Vars");
            var store = new WorkspaceStore(root);
            var shop = store.CreateCollection(created, "Shop");
            var list = store.CreateRequest(shop, "list");
            (list.Url, list.Headers) = ("https://api.test/users", [new() { Key = "Authorization", Value = "Bearer {{token}}" }]);
            store.Save(list);
            var dev = store.CreateEnvironment(created, "Dev");
            dev.Variables = [new() { Key = "token", Value = "t-1" }];
            store.Save(dev);
            var (main, window) = await PluginShellKit.OpenWindowAsync(root);
            var ws = main.Workspace!;
            var env = ws.Workspace.Environments.Single();
            ws.SetActiveEnvironment(env);
            var request = ws.Workspace.Collections.Single().Requests.Single();
            ws.Open(request);
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);

            // Path variables: typed into the URL, a row per :name; a name being typed keeps its value.
            tab.Url = "https://api.test/users/:i";
            Assert.Equal(["i"], tab.PathParams.Select(p => p.Key));
            tab.PathParams[0].Value = "42";
            tab.Url = "https://api.test/users/:id/posts/:post";
            tab.Url = "https://api.test/users/:id/posts/:post?x=:no";
            Assert.Equal([("id", ""), ("post", "")], tab.PathParams.Select(p => (p.Key, p.Value)));
            tab.Url = "https://api.test/users/:id";
            tab.PathParams[0].Value = "42";
            Assert.Equal("https://api.test/users/42", ws.CreateVariableContext(request).Resolve(tab.BuildRequest().UrlWithPathVariables()));
            tab.Save();
            Assert.Equal([("id", "42")], request.PathVariables!.Select(v => (v.Key, v.Value)));

            // Extract to variable: the URL's selected host becomes {{baseUrl}} in the environment.
            UrlBox? url = null;
            await PluginShellKit.Until(() => (url = window.GetVisualDescendants().OfType<UrlBox>().FirstOrDefault(u => u.DataContext == tab)) is not null, "the URL box");
            (url!.SelectionStart, url.SelectionEnd) = (0, "https://api.test".Length);
            var menu = new ContextMenu();
            VariableMenu.FillBox(menu, url!);
            Assert.Contains(menu.Items.OfType<MenuItem>(), i => i.Header as string == "Extract to variable…");
            var replace = VariableMenu.ReplaceLater(url!);
            Assert.Equal("Environment Dev", ws.SetVariable(VariableScope.Environment, request, "baseUrl", "https://api.test"));
            replace("{{baseUrl}}");
            Assert.Equal("{{baseUrl}}/users/:id", tab.Url);
            Assert.Equal("https://api.test", env.Variables.Single(v => v.Key == "baseUrl").Value);
            Assert.Equal("Collection Shop", ws.SetVariable(VariableScope.Collection, request, "page", "1"));
            Assert.Equal("1", ws.Workspace.Collections.Single().Variables.Single(v => v.Key == "page").Value);
            ws.SetVariable(VariableScope.Environment, request, "apiKey", "k-1", secret: true);
            var apiKey = env.Variables.Single(v => v.Key == "apiKey");
            Assert.Equal(("", true, "k-1"), (apiKey.Value, apiKey.Secret, ws.State.CurrentValue(env.Id, "apiKey")));
            tab.Save();

            // Rename everywhere: refused with unsaved edits, then the definition, its current value and the header follow.
            tab.Description = "dirty";
            Assert.Null(await ws.RenameVariableAsync("token", "accessToken"));
            tab.Save();
            ws.State.Set(env.Id, "token", "t-2");
            Assert.True(await ws.RenameVariableAsync("token", "accessToken") > 0);
            Assert.Equal("Bearer {{accessToken}}", request.Headers.Single().Value);
            Assert.Contains("{{accessToken}}", File.ReadAllText(request.Path));
            Assert.Contains(env.Variables, v => v.Key == "accessToken");
            Assert.Equal(("t-2", (string?)null), (ws.State.CurrentValue(env.Id, "accessToken"), ws.State.CurrentValue(env.Id, "token")));
            Assert.Equal("Bearer {{accessToken}}", tab.Headers.Single().Value); // the clean tab reloaded

            // A password-like variable with a shared value is flagged until it's made secret.
            var row = new EnvVarViewModel { Key = "dbPassword", Value = "hunter2" };
            Assert.True(row.LooksSecret);
            row.Secret = true;
            Assert.False(row.LooksSecret);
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
