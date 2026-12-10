using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>An environment locked to a collection: stored in its file only when set, and applied only to that collection's requests.</summary>
public sealed class EnvironmentLockTests
{
    [Fact]
    public void A_locked_environment_applies_only_to_its_collection_and_round_trips()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-envlock-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ws = WorkspaceStore.Create(root, "Lock");
            var store = new WorkspaceStore(root);
            var (shop, admin) = (store.CreateCollection(ws, "Shop"), store.CreateCollection(ws, "Admin"));
            var (inShop, inAdmin) = (store.CreateRequest(shop, "list"), store.CreateRequest(admin, "users"));
            var shared = store.CreateEnvironment(ws, "Shared");
            var locked = store.CreateEnvironment(ws, "Shop dev");
            locked.CollectionId = shop.Id;
            locked.Variables = [new() { Key = "baseUrl", Value = "https://shop.test" }];
            store.Save(locked);

            Assert.Equal("https://shop.test", VariableContext.For(ws, inShop, locked).Resolve("{{baseUrl}}"));
            var elsewhere = VariableContext.For(ws, inAdmin, locked, new Dictionary<string, string> { ["baseUrl"] = "current" });
            Assert.Empty(elsewhere.Environment); // neither its values nor its current values reach another collection
            Assert.True(shared.AppliesTo(admin));

            Assert.DoesNotContain("collectionId", File.ReadAllText(shared.Path)); // unlocked files keep their bytes
            Assert.Equal(shop.Id, new WorkspaceStore(root).Load().Environments.Single(e => e.Name == "Shop dev").CollectionId);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
