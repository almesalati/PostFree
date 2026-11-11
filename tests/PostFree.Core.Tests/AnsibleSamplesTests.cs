using PostFree.Core.Ansible;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>The Ansible pane's samples: written to a workspace they load as its tree, validate cleanly and keep their bytes when saved again.</summary>
public sealed class AnsibleSamplesTests
{
    [Fact]
    public void Samples_load_validate_and_round_trip()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-ansible-samples-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Samples");
        try
        {
            var store = new WorkspaceStore(root);
            foreach (var (path, text) in AnsibleSamples.Files()) store.SaveAnsible(path, text);

            var files = store.LoadAnsible();
            Assert.Equal(["demo-site.yml", "hello.yml", "system-report.yml"], files.Where(f => f.Kind == AnsibleFileKind.Playbook).Select(f => f.Path).Order());
            Assert.Equal(["inventory/docker-lab.yml", "inventory/local.yml"], files.Where(f => f.Kind == AnsibleFileKind.Inventory).Select(f => f.Path).Order());
            var role = store.LoadRole("demo");
            Assert.Equal(5, role.Tasks.Count);
            Assert.Single(role.Handlers);
            Assert.Equal(["motd.j2"], role.Templates);
            Assert.Empty(AnsibleValidator.ValidateRole(role)); // not even a warning: samples are what good looks like

            var ctx = new AnsibleContext
            {
                Roles = new Dictionary<string, AnsibleRole> { ["demo"] = role },
                InventoryVars = new HashSet<string>(files.Where(f => f.Kind == AnsibleFileKind.Inventory).SelectMany(f => AnsibleInventory.Parse(store.ReadAnsible(f.Path)).VarNames())),
            };
            foreach (var (path, text) in AnsibleSamples.Files().Where(f => f.Path.EndsWith(".yml", StringComparison.Ordinal) && !f.Path.Contains('/', StringComparison.Ordinal)))
            {
                var book = AnsiblePlaybook.Parse(text);
                Assert.Empty(AnsibleValidator.Validate(book, ctx));
                Assert.Equal(text, book.ToYaml()); // the editor saves the same bytes: no reformatting on the first edit
                Assert.StartsWith("#", text, StringComparison.Ordinal); // the comment that says what it shows survives
            }
            Assert.Contains("ansible_connection: local", AnsibleInventory.Parse(store.ReadAnsible("inventory/local.yml")).ToYaml(), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
