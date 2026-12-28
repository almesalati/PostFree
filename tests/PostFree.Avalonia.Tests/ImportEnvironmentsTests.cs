using FluentAvalonia.UI.Controls;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>An import's environments show in the sidebar right away, belong to its collection and apply to its requests.</summary>
[Collection(nameof(SmokeTests))] // the dialog override
public sealed class ImportEnvironmentsTests
{
    [Fact]
    public Task Imported_environments_show_with_their_collection() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-impenv-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "W");
            var store = new WorkspaceStore(root);
            store.CreateRequest(store.CreateCollection(created, "Existing"), "r");
            string File_(string name, string text)
            {
                var path = Path.Combine(root, name);
                File.WriteAllText(path, text);
                return path;
            }
            var (title, report) = ("", "");
            Ui.ContentDialogOverride = d =>
            {
                (title, report) = ((string)d.Title!, (string)d.Content!);
                return Task.FromResult(FAContentDialogResult.None);
            };
            var ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
            ws.Open(ws.Workspace.Collections.Single().Requests.Single()); // another collection is being worked on
            string[] Shown() => [.. ws.Sidebar.Environments.OfType<SidebarEnvironment>().Select(e => e.Model.Name)];

            await ws.ImportFilesAsync([File_("shop.yaml", """
                type: collection.insomnia.rest/5.0
                name: Shop
                collection:
                  - { name: list, url: "{{ _.host }}/list", method: GET, meta: { id: req_1 } }
                environments:
                  name: Base Environment
                  data: { host: https://shop.test }
                """)]);

            Assert.Equal(("Import finished", """
                shop.yaml (Insomnia v5 file)
                • Collection "Shop": 1 request
                • Environment "Base Environment": only for "Shop", already active there
                """.ReplaceLineEndings("\n")), (title, report));
            Assert.Equal("Shop", ws.Sidebar.ActiveFolder?.Name);
            Assert.Equal(["Base Environment"], Shown());
            var list = ws.Workspace.Collections.Single(c => c.Name == "Shop").Requests.Single();
            ws.Open(list); // the collection's only environment is active there
            Assert.Equal("https://shop.test/list", ws.CreateVariableContext(list).Resolve(list.Url));

            // An environment file before its collection in one pick; then one on its own.
            const string env = """{ "name": "NAME", "values": [ { "key": "k", "value": "1" } ] }""";
            await ws.ImportFilesAsync([File_("e.json", env.Replace("NAME", "Admin dev")), File_("c.json", """{ "info": { "name": "Admin" }, "item": [] }""")]);
            Assert.Equal(["Admin dev"], Shown());
            Assert.StartsWith("Added 1 collection and 1 environment from 2 of 2 files.", report);
            Assert.Contains("e.json (Postman environment)\n• Environment \"Admin dev\": only for \"Admin\"\n", report);
            await ws.ImportFilesAsync([File_("s.json", env.Replace("NAME", "Shared"))]);
            Assert.Contains("\"Shared\": shared by every collection", report);
            Assert.Equal(["Admin dev", "Shared"], Shown());
            Assert.Null(ws.Workspace.Environments.Single(e => e.Name == "Shared").CollectionId);
            Assert.Equal("Admin", new WorkspaceStore(root).Load() is var saved ? saved.Collections.Single(c => c.Id == saved.Environments.Single(e => e.Name == "Admin dev").CollectionId).Name : "");

            // A second copy is named as one; a file that fails comes first, and the title says so.
            await ws.ImportFilesAsync([Path.Combine(root, "c.json"), File_("bad.json", "{}")]);
            Assert.Equal("Import finished, some files were not imported", title);
            Assert.Contains("You already had a collection named \"Admin\"", report);
            Assert.InRange(report.IndexOf("Could not import \"bad.json\"", StringComparison.Ordinal), 0, report.IndexOf("c.json (", StringComparison.Ordinal));
            await ws.ImportFilesAsync([Path.Combine(root, "bad.json")]);
            Assert.Equal("Nothing was imported", title);
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    });
}
