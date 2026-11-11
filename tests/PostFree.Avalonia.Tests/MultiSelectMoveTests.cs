using PostFree.Core.Brokers;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Several rows selected and moved at once in the brokers, environments, databases, scripts and Ansible panes.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class MultiSelectMoveTests
{
    [Fact]
    public Task A_selection_moves_together_and_a_row_inside_a_moved_folder_goes_with_it() => Sta.Run(async () =>
    {
        var (root, _) = Generate(); // databases: group Local with the connection shop
        var store = new WorkspaceStore(root);
        var created = store.Load();
        var ops = new BrokerGroup { Name = "Ops" };
        store.Save(ops, store.BrokersPath);
        store.Save(new BrokerModel { Name = "a" });
        store.Save(new BrokerModel { Name = "b", Seq = 1 });
        store.Save(new SavedQuery { Name = "q1", Sql = "select 1;" }, store.DatabasesPath);
        store.Save(new SavedQuery { Name = "q2", Sql = "select 2;" }, store.DatabasesPath);
        store.CreateEnvironment(created, "Dev");
        store.CreateEnvironment(created, "Prod");
        store.CreateEnvironment(created, "Old", "archive");
        store.SaveScript("one.sql", "select 1;\n");
        store.SaveScript("two.sql", "select 2;\n");
        store.SaveScript("lib/three.sql", "select 3;\n");
        store.CreateScriptFolder("done");
        const string play = "- hosts: all\n  tasks: []\n";
        store.SaveAnsible("a.yml", play);
        store.SaveAnsible("b.yml", play);
        store.CreateAnsibleFolder("web");
        var (window, _, ws) = await Open(root);
        try
        {
            // Brokers: two selected, Move to the group; the menu counts them.
            var brokers = ws.Brokers;
            await brokers.WhenIdle;
            BrokerRow B(string name) => brokers.Rows.Single(r => r.Name == name);
            brokers.Selection = [B("a"), B("b")];
            var batch = brokers.Batch(B("a"));
            Assert.Equal(2, batch.Count);
            Assert.Equal(2, brokers.Batch(B("b")).Count);
            await brokers.MoveToCommand.ExecuteAsync(brokers.MoveTargets(batch).Single(t => t.Label == "Ops").Request);
            await brokers.WhenIdle;
            Assert.Equal(["Ops", " a", " b"], brokers.Rows.Select(r => new string(' ', r.Depth) + r.Name));
            brokers.Selection = [];
            Assert.Single(brokers.Batch(B("a"))); // not in the selection: just the row

            // Databases: two saved queries dropped on a group; a group and a query inside it move as the group.
            var db = ws.Databases;
            await db.WhenIdle;
            DbNode D(string name) => db.Rows.Single(r => r.Name == name);
            db.Selection = [D("q1"), D("q2")];
            Assert.True(db.CanDrop(db.Batch(D("q1")), D("Local")));
            await db.DropOnto(db.Batch(D("q1")), D("Local"));
            await db.WhenIdle;
            Assert.True(File.Exists(Path.Combine(store.DatabasesPath, "Local", "q2" + WorkspaceStore.QueryExt)));
            Assert.False(db.CanDrop([D("Local"), D("q1")], D("q1"))); // a group can't go into itself
            Assert.False(db.CanDrop([D("q1"), D("one")], null)); // workspace items and scripts don't move together

            // Scripts (through the Databases pane's library rows): a script and a folder into another folder.
            db.Selection = [D("one"), D("lib")];
            await db.DropOnto(db.Batch(D("one")), D("done"));
            await db.WhenIdle;
            await ws.Scripts.WhenIdle;
            Assert.True(File.Exists(store.ScriptFullPath("done/one.sql")));
            Assert.True(File.Exists(store.ScriptFullPath("done/lib/three.sql")));

            // Script library pane: a selection dragged together.
            var lib = ws.Scripts;
            var two = lib.Find("two.sql")!;
            lib.Selection = [two, lib.Find("done/one.sql")!];
            Assert.True(ScriptLibraryViewModel.CanMove(lib.Batch(two), null)); // to the top: one.sql moves, two.sql stays
            await lib.MoveAsync(lib.Batch(two), lib.Find("done/lib"));
            await lib.WhenIdle;
            Assert.True(File.Exists(store.ScriptFullPath("done/lib/two.sql")) && File.Exists(store.ScriptFullPath("done/lib/one.sql")));

            // Environments: Dev and Prod with Move to ▸ archive.
            var envs = ws.Sidebar.Environments.OfType<SidebarEnvironment>().ToList();
            ws.Sidebar.EnvironmentSelection = [.. envs.Where(e => e.Name is "Dev" or "Prod")];
            var dev = envs.Single(e => e.Name == "Dev");
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)dev.MoveTargets.Single(t => t.Label == "archive").Command!).ExecuteAsync(null);
            Assert.All(ws.Workspace.Environments, e => Assert.Equal("archive", e.Folder));

            // Ansible: two playbooks into a folder.
            var ansible = ws.Ansible;
            await ansible.ReloadAsync();
            AnsibleNode A(string path) => ansible.Roots[0].Children.SelectMany(n => n.Children.Prepend(n)).Single(n => n.Path == path);
            ansible.Selection = [A("a.yml"), A("b.yml")];
            await ansible.MoveAsync(ansible.Batch(A("a.yml")), A("web"));
            Assert.True(File.Exists(store.AnsibleFullPath("web/a.yml")) && File.Exists(store.AnsibleFullPath("web/b.yml")));
        }
        finally { Close(window, root); }
    });
}
