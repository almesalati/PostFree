using PostFree.Core.Erd;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Folders in the Databases pane: SQL scripts nested by their script folders, and groups, connections, queries, diagrams and scripts moved between them.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class DatabaseFoldersTests
{
    [Fact]
    public Task Items_move_between_groups_and_scripts_between_script_folders() => Sta.Run(async () =>
    {
        var (root, connection) = Generate(); // group Local holding the connection shop
        var store = new WorkspaceStore(root);
        store.Save(new DbGroup { Name = "Archive" }, store.DatabasesPath);
        store.Save(new SavedQuery { Name = "count", ConnectionId = connection.Id, Sql = "select count(*) from people;" }, store.DatabasesPath);
        store.Save(new ErdDiagram { Name = "design", Model = new ErdModel() }, store.DatabasesPath);
        store.SaveScript("top.sql", "select 1;\n");
        store.SaveScript("reports/daily.sql", "select 2;\n");
        store.SaveScript("lib/helpers.js", "module.exports = {};\n");
        store.CreateScriptFolder("drafts");
        var (window, _, ws) = await Open(root);
        try
        {
            var db = ws.Databases;
            await ws.Scripts.WhenIdle;
            await db.WhenIdle;
            DbNode Row(string name) => db.Rows.Single(r => r.Name == name);
            async Task Idle() { await db.WhenIdle; await ws.Scripts.WhenIdle; await db.WhenIdle; }

            // The library nests by folder: an empty folder shows (to file scripts in), a JavaScript-only one doesn't.
            var library = db.Rows.Single(r => r is { Kind: DbNodeKind.Library, IsScriptFolder: false });
            Assert.Equal(["drafts", "reports", "top"], db.Rows.Where(r => r.Parent == library).Select(r => r.Name));
            Assert.Equal(("2", "1"), (library.Detail, Row("reports").Detail));
            Assert.DoesNotContain(db.Rows, r => r.Name == "lib");

            // A saved query and a diagram dropped on a group move into its folder.
            await db.DropOnto(Row("count"), Row("Archive"));
            await Idle();
            await db.MoveToGroupAsync(Row("design"), Row("Archive").Group);
            await Idle();
            var archive = Path.Combine(store.DatabasesPath, "Archive");
            Assert.True(File.Exists(Path.Combine(archive, "count" + WorkspaceStore.QueryExt)));
            Assert.True(File.Exists(Path.Combine(archive, "design" + WorkspaceStore.DiagramExt)));
            Assert.Equal(Row("Archive"), Row("count").Parent);

            // A group moves with everything in it, and can't go into itself or a group inside it.
            await db.DropOnto(Row("Local"), Row("Archive"));
            await Idle();
            Assert.True(File.Exists(Path.Combine(archive, "Local", "shop" + WorkspaceStore.ConnectionExt)));
            Assert.Equal(Row("Archive"), Row("Local").Parent);
            Assert.False(db.CanDrop(Row("Archive"), Row("shop")));
            Assert.Empty(db.MoveTargets(Row("Archive"))); // already at the top, and Local is inside it
            Assert.Equal(["Top level", "Archive"], db.MoveTargets(Row("shop")).Select(t => t.Label));

            // Workspace items don't go into the script library, nor scripts into groups; a script moves between script folders.
            Assert.False(db.CanDrop(Row("count"), Row("reports")));
            Assert.False(db.CanDrop(Row("top"), Row("Archive")));
            Assert.False(db.CanDrop(Row("daily"), Row("reports"))); // already there
            await db.DropOnto(Row("top"), Row("daily")); // onto a script: into its folder
            await Idle();
            Assert.True(File.Exists(store.ScriptFullPath("reports/top.sql")));
            await db.MoveToCommand.ExecuteAsync(db.MoveTargets(Row("reports")).Single(t => t.Label == "drafts").Request);
            await Idle();
            Assert.True(File.Exists(store.ScriptFullPath("drafts/reports/daily.sql")));
            Assert.Equal(Row("drafts"), Row("reports").Parent);
        }
        finally { Close(window, root); }
    });
}
