using PostFree.Core.Brokers;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Manual order: brokers, database groups and connections dropped in front of a row keep that place.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class ManualOrderTests
{
    [Fact]
    public Task Rows_dropped_in_front_of_a_row_keep_their_place() => Sta.Run(async () =>
    {
        var (root, _) = Generate(); // databases: group Local with the connection shop
        var store = new WorkspaceStore(root);
        foreach (var (name, seq) in new[] { ("a", 0), ("b", 1), ("c", 2) }) store.Save(new BrokerModel { Name = name, Seq = seq });
        var local = store.LoadDatabases().Root.Groups.Single();
        store.Save(new DbConnectionModel { Name = "second", Engine = DbEngine.Sqlite, File = "data/shop.db", Seq = 1 }, local.Path);
        store.Save(new DbGroup { Name = "Archive", Seq = 1 }, store.DatabasesPath);
        var (window, _, ws) = await Open(root);
        try
        {
            // Brokers: c in front of a, kept on disk (the files' seq).
            var brokers = ws.Brokers;
            await brokers.WhenIdle;
            BrokerRow B(string name) => brokers.Rows.Single(r => r.Name == name);
            Assert.False(brokers.CanPlaceBefore([B("a")], B("a")));
            await brokers.DropOnto([B("c")], B("a"), before: true);
            await brokers.WhenIdle;
            Assert.Equal(["c", "a", "b"], brokers.Rows.Select(r => r.Name));
            Assert.Equal(["c", "a", "b"], store.LoadBrokers().Brokers.Select(b => b.Name));

            // Database: second in front of shop in Local; Archive in front of Local at the top.
            var db = ws.Databases;
            await db.WhenIdle;
            DbNode D(string name) => db.Rows.Single(r => r.Name == name);
            Assert.Equal(["Local", "Archive"], db.Rows.Where(r => r.Kind == DbNodeKind.Group).Select(r => r.Name));
            await db.PlaceBeforeAsync([D("second")], D("shop"));
            Assert.Equal(["second", "shop"], db.Rows.Where(r => r.Kind == DbNodeKind.Connection).Select(r => r.Name));
            await db.PlaceBeforeAsync([D("Archive")], D("Local"));
            Assert.Equal(["Archive", "Local"], db.Rows.Where(r => r.Kind == DbNodeKind.Group).Select(r => r.Name));
            Assert.False(db.CanPlaceBefore([D("Local")], D("shop"))); // a group can't go into itself
        }
        finally { Close(window, root); }
    });
}
