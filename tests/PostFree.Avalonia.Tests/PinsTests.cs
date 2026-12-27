using PostFree.Core.Brokers;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Pinned environments, brokers, connections and playbooks: at the top of their panes, first in quick open, local state only.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class PinsTests
{
    [Fact]
    public Task Pinned_items_sit_at_the_top_and_lead_quick_open_without_touching_the_workspace_files() => Sta.Run(async () =>
    {
        var (root, connection) = Generate(); // databases: group Local with the connection shop
        var store = new WorkspaceStore(root);
        var created = store.Load();
        store.CreateEnvironment(created, "Alpha");
        store.CreateEnvironment(created, "Zulu", "regions");
        store.Save(new BrokerModel { Name = "alpha-bus" });
        store.Save(new BrokerModel { Name = "zulu-bus", Seq = 1 });
        store.SaveAnsible("site.yml", "- hosts: all\n  tasks: []\n");
        store.SaveAnsible("web/deploy.yml", "- hosts: all\n  tasks: []\n");
        var (window, main, ws) = await Open(root);
        try
        {
            await ws.Brokers.WhenIdle;
            await ws.Ansible.ReloadAsync();
            var filesBefore = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(f => !f.Contains(".postfree", StringComparison.Ordinal) && !f.Contains(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) // the commit in the background still writes the git index
                .ToDictionary(f => f, File.ReadAllText);

            // Environments: the pinned one first in the section and in the pickers.
            ws.Sidebar.Environments.OfType<SidebarEnvironment>().Single(e => e.Name == "Zulu").TogglePinCommand.Execute(null);
            var top = Assert.IsType<SidebarEnvironment>(ws.Sidebar.Environments[0]);
            Assert.True(top is { Name: "Zulu", IsPinnedCopy: true });
            Assert.Equal("Zulu", ws.EnvironmentOptions[1].Name); // after "No environment"

            // Brokers, connections and playbooks.
            ws.Brokers.TogglePinCommand.Execute(ws.Brokers.Brokers.Single(b => b.Name == "zulu-bus"));
            Assert.True(ws.Brokers.Rows[0] is { Name: "zulu-bus", IsPinnedCopy: true });
            var shop = ws.Databases.Rows.Single(r => r.Kind == DbNodeKind.Connection && r.Connection!.Id == connection.Id);
            ws.Databases.TogglePinCommand.Execute(shop);
            Assert.Equal(DbNodeKind.Pinned, ws.Databases.Rows[0].Kind);
            Assert.Equal("shop", ws.Databases.Rows[1].Name);
            var deploy = ws.Ansible.PlaybooksSection.Children.SelectMany(n => n.Children.Prepend(n)).Single(n => n.Path == "web/deploy.yml");
            ws.Ansible.TogglePinCommand.Execute(deploy);
            Assert.Equal("Pinned", ws.Ansible.Roots[0].Name);
            Assert.Equal(["deploy"], ws.Ansible.Roots[0].Children.Select(c => c.Name));

            // Quick open: the pinned items before everything else.
            var palette = main.Palette;
            palette.Open(PaletteMode.Requests);
            Assert.Equal(["shop", "zulu-bus", "deploy"], palette.Items.Take(3).Select(i => i.Title));
            Assert.All(palette.Items.Take(3), i => Assert.StartsWith("Pinned · ", i.Detail));
            palette.IsOpen = false;

            // Pins are local: no workspace file changed; unpinning removes the section.
            Assert.All(filesBefore, kv => Assert.Equal(kv.Value, File.ReadAllText(kv.Key)));
            ws.Ansible.TogglePinCommand.Execute(deploy);
            Assert.Equal("Playbooks", ws.Ansible.Roots[0].Name);
        }
        finally { Close(window, root); }
    });
}
