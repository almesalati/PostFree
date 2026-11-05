using System.Text.Json;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Core.Text;

namespace PostFree.Core.Tests;

/// <summary>Folder defaults: which folder gives a field, what setting them on a host does, and that a folder's copy keeps them. The file format is pinned in HostsTests.</summary>
public sealed class HostDefaultsTests
{
    static (HostGroup Outer, HostGroup Inner) Nested(HostDefaults? outer, HostDefaults? inner)
    {
        var root = new HostGroup { Name = "" };
        var o = new HostGroup { Name = "Outer", Parent = root, Defaults = outer };
        var i = new HostGroup { Name = "Inner", Parent = o, Defaults = inner };
        return (o, i);
    }

    static HostModel? None(Guid _) => null;

    [Fact]
    public void Each_field_comes_from_the_nearest_folder_that_sets_it()
    {
        var (_, inner) = Nested(
            new HostDefaults { User = "outer", Port = 2222, Labels = ["a"], Environment = "prod" },
            new HostDefaults { User = "inner", Labels = [] }); // an empty list sets nothing
        var d = HostDefaults.For(inner);
        Assert.Equal(("inner", 2222, "prod"), (d.User, d.Port!.Value, d.Environment));
        Assert.Equal(["a"], d.Labels);
        Assert.True(HostDefaults.For(null).IsEmpty);
        Assert.True(new HostDefaults { Labels = [], JumpHosts = [] }.IsEmpty);
    }

    [Fact]
    public void A_folder_decides_only_what_no_nearer_folder_sets()
    {
        var (outer, inner) = Nested(new HostDefaults { User = "outer", Port = 2222 }, new HostDefaults { User = "inner" });
        var there = new HostModel { Group = outer };
        var below = new HostModel { Group = inner };
        Assert.Equal(("outer", 2222), (HostDefaults.Deciding(outer, there).User, HostDefaults.Deciding(outer, there).Port!.Value));
        Assert.Equal(((string?)null, 2222), (HostDefaults.Deciding(outer, below).User, HostDefaults.Deciding(outer, below).Port!.Value));
    }

    [Fact]
    public void Applying_sets_only_what_is_set_and_tells_when_nothing_changes()
    {
        var host = new HostModel { User = "me", Port = 2200, Environment = "dev", Labels = ["gpu"], Description = "mine" };
        var d = new HostDefaults { User = "deploy", Labels = ["web", "GPU"] };
        Assert.True(d.ApplyTo(host, None, write: false));
        Assert.Equal("me", host.User); // only told
        Assert.True(d.ApplyTo(host, None));
        Assert.Equal(("deploy", 2200, "dev", "mine"), (host.User, host.Port!.Value, host.Environment, host.Description));
        Assert.Equal(["gpu", "web"], host.Labels); // added to the host's own, one spelling
        Assert.False(d.ApplyTo(host, None));

        // Port 22 is the file's null; a key file only with key sign-in, which another kind clears.
        var keyed = new HostModel { Port = 2200, Auth = SshAuthKind.PrivateKey, KeyPath = "old" };
        Assert.True(new HostDefaults { Port = 22, KeyPath = "new" }.ApplyTo(keyed, None));
        Assert.Equal(((int?)null, "new"), (keyed.Port, keyed.KeyPath));
        Assert.True(new HostDefaults { Auth = SshAuthKind.DefaultKeys }.ApplyTo(keyed, None));
        Assert.Equal((SshAuthKind.DefaultKeys, (string?)null), (keyed.Auth, keyed.KeyPath));
        Assert.False(new HostDefaults { KeyPath = "unused" }.ApplyTo(keyed, None));

        // Key sign-in with no key file anywhere stays as it was; with the file from a folder above, a host without one takes it.
        var plain = new HostModel();
        Assert.False(new HostDefaults { Auth = SshAuthKind.PrivateKey }.ApplyTo(plain, None));
        Assert.Equal(SshAuthKind.Password, plain.Auth);
        var (_, inner) = Nested(new HostDefaults { KeyPath = "above" }, new HostDefaults { Auth = SshAuthKind.PrivateKey });
        plain.Group = inner;
        Assert.True(HostDefaults.Deciding(inner, plain).ApplyTo(plain, None));
        Assert.Equal((SshAuthKind.PrivateKey, "above"), (plain.Auth, plain.KeyPath));
        var ownKey = new HostModel { Auth = SshAuthKind.PrivateKey, KeyPath = "mine", Group = inner };
        Assert.False(HostDefaults.Deciding(inner, ownKey).ApplyTo(ownKey, None));
    }

    [Fact]
    public void A_host_without_ssh_takes_only_the_environment_and_labels()
    {
        var host = new HostModel { Protocols = new HostProtocols { Ssh = false, Rdp = new RdpSettings() } };
        var d = new HostDefaults { User = "deploy", Port = 2222, Auth = SshAuthKind.DefaultKeys, Environment = "prod", Labels = ["win"] };
        Assert.True(d.ApplyTo(host, None));
        Assert.Equal(((string?)null, (int?)null, SshAuthKind.Password, "prod"), (host.User, host.Port, host.Auth, host.Environment));
        Assert.Equal(["win"], host.Labels);
    }

    [Fact]
    public void A_route_never_breaks_a_host()
    {
        HostModel bastion = new() { Name = "bastion" }, edge = new() { Name = "edge", JumpHosts = [bastion.Id] }, web = new() { Name = "web" };
        bastion.JumpHosts = [edge.Id];
        Dictionary<Guid, HostModel> hosts = new() { [bastion.Id] = bastion, [edge.Id] = edge, [web.Id] = web };
        HostModel? Find(Guid id) => hosts.GetValueOrDefault(id);
        var gone = Guid.NewGuid();

        // A deleted jump host is dropped; only deleted ones: nothing is set.
        Assert.True(new HostDefaults { JumpHosts = [gone, edge.Id] }.ApplyTo(web, Find));
        Assert.Equal([edge.Id], web.JumpHosts);
        Assert.False(new HostDefaults { JumpHosts = [gone] }.ApplyTo(web, Find));
        Assert.Equal([edge.Id], web.JumpHosts);

        // The host itself, and a chain that comes back to it: it keeps its own route.
        Assert.False(new HostDefaults { JumpHosts = [bastion.Id] }.ApplyTo(bastion, Find));
        Assert.Equal([edge.Id], bastion.JumpHosts);
        Assert.False(new HostDefaults { JumpHosts = [bastion.Id] }.ApplyTo(edge, Find));
        Assert.Equal([bastion.Id], edge.JumpHosts);
    }

    [Fact]
    public void A_copy_of_a_folder_keeps_every_saved_field()
    {
        var group = new HostGroup { Name = "Production", Seq = 4, Path = "p", Defaults = new HostDefaults { User = "deploy" } };
        var copy = group.Copy();
        Assert.NotSame(group, copy);
        Assert.Equal(JsonSerializer.Serialize(group, WorkspaceStore.Json), JsonSerializer.Serialize(copy, WorkspaceStore.Json));
        Assert.Equal("p", copy.Path);
        copy.Seq = 9;
        Assert.Equal(4, group.Seq);
    }

    [Fact]
    public void Defaults_have_no_place_for_a_secret()
    {
        var names = typeof(HostDefaults).GetProperties().Where(p => p.CanWrite).Select(p => p.Name).ToList();
        Assert.Equal(["User", "Port", "Auth", "KeyPath", "JumpHosts", "Environment", "Labels"], names);
    }

    [Fact]
    public void Natural_order_compares_numbers_by_value()
    {
        string[] sorted = ["10.0.0.9", "10.0.0.10", "10.0.1.1", "web2", "WEB10", "web10a"];
        Assert.Equal(sorted, sorted.Reverse().Order(NaturalComparer.Instance));
    }
}
