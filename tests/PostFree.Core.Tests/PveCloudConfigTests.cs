using PostFree.Core.Proxmox;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>The cloud-init builder's profiles: the cloud-config they make, the extra YAML merge, cicustom, and the pinned file.</summary>
public sealed class PveCloudConfigTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-ci-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    static PveCloudProfile Web() => new()
    {
        Id = Guid.Parse("44444444-2222-3333-4444-555555555555"), Name = "Web server", Timezone = "Europe/Berlin", User = "ops", Groups = "docker, adm",
        SshKeys = ["ssh-ed25519 AAAA me@pc", " ", "ssh-ed25519 AAAA me@pc"], Packages = ["nginx", "curl"], PackageUpgrade = true,
        Files = [new() { Path = "/etc/motd", Content = "Hello\r\nfrom PostFree\n", Permissions = "0644" }],
        RunCmd = ["systemctl enable --now nginx"], Reboot = true,
    };

    [Fact]
    public void A_profile_makes_a_cloud_config_with_literal_blocks_and_the_guest_agent()
    {
        var (yaml, error) = PveCloudConfig.Yaml(Web());
        Assert.Null(error);
        Assert.Equal("""
            #cloud-config
            timezone: Europe/Berlin
            users:
            - default
            - name: ops
              sudo: ALL=(ALL) NOPASSWD:ALL
              shell: /bin/bash
              groups: docker, adm
              lock_passwd: true
              ssh_authorized_keys:
              - ssh-ed25519 AAAA me@pc
            package_update: true
            package_upgrade: true
            packages:
            - qemu-guest-agent
            - nginx
            - curl
            ssh_pwauth: false
            disable_root: true
            write_files:
            - path: /etc/motd
              content: |
                Hello
                from PostFree
              permissions: "0644"
            runcmd:
            - systemctl enable --now qemu-guest-agent
            - systemctl enable --now nginx
            power_state:
              mode: reboot
              condition: true
              message: Rebooting after cloud-init

            """.ReplaceLineEndings("\n"), yaml);

        var bare = new PveCloudProfile { Name = "x", GuestAgent = false, PackageUpdate = false, SshKeys = ["ssh-ed25519 K"] };
        Assert.Equal("#cloud-config\nssh_authorized_keys:\n- ssh-ed25519 K\nssh_pwauth: false\ndisable_root: true\n", PveCloudConfig.Yaml(bare).Yaml);
    }

    [Fact]
    public void Extra_yaml_merges_lists_maps_and_values_and_reports_errors()
    {
        var p = Web();
        p.Extra = "packages: [htop]\nssh_pwauth: true\npower_state:\n  delay: 1\nntp:\n  enabled: true\n";
        var (yaml, error) = PveCloudConfig.Yaml(p);
        Assert.Null(error);
        Assert.Contains("- curl\n- htop\n", yaml, StringComparison.Ordinal);
        Assert.Contains("ssh_pwauth: true\n", yaml, StringComparison.Ordinal);
        Assert.Contains("  message: Rebooting after cloud-init\n  delay: 1\n", yaml, StringComparison.Ordinal);
        Assert.Contains("ntp:\n  enabled: true\n", yaml, StringComparison.Ordinal);

        p.Extra = "packages: [htop\n";
        Assert.StartsWith("Extra cloud-config, line", PveCloudConfig.Yaml(p).Error, StringComparison.Ordinal);
        p.Extra = "- just a list";
        Assert.NotNull(PveCloudConfig.Yaml(p).Error);
    }

    [Fact]
    public void Cicustom_keeps_other_parts_and_the_snippet_name_follows_the_profile()
    {
        Assert.Equal("user=local:snippets/a.yaml,network=local:snippets/n.yaml", PveCloudConfig.WithUser("user=local:snippets/old.yaml,network=local:snippets/n.yaml", "local:snippets/a.yaml"));
        Assert.Equal("network=local:snippets/n.yaml", PveCloudConfig.WithUser("user=x,network=local:snippets/n.yaml", null));
        Assert.Null(PveCloudConfig.WithUser("user=x", null));
        Assert.Equal("local:snippets/a.yaml", PveCloudConfig.UserOf("network=n, user=local:snippets/a.yaml"));
        Assert.Equal("postfree-web-server.yaml", Web().SnippetName);
    }

    [Fact]
    public void Profile_files_are_pinned()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var p = new PveCloudProfile { Id = Guid.Parse("44444444-2222-3333-4444-555555555555"), Name = "Base", User = "ops", SshKeys = ["ssh-ed25519 K"], Packages = ["curl"] };
        store.Save(p);

        Assert.Equal(Path.Combine(_root, "proxmox", "cloud-init", "Base.cloudinit.json"), p.Path);
        Assert.Equal("""
            {
              "id": "44444444-2222-3333-4444-555555555555",
              "name": "Base",
              "user": "ops",
              "sudo": true,
              "shell": "/bin/bash",
              "sshKeys": [
                "ssh-ed25519 K"
              ],
              "packageUpdate": true,
              "packageUpgrade": false,
              "packages": [
                "curl"
              ],
              "guestAgent": true,
              "sshPasswordAuth": false,
              "disableRoot": true,
              "files": [],
              "runCmd": [],
              "reboot": false,
              "seq": 0
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(p.Path));

        var list = store.LoadProxmox();
        Assert.Empty(list.Notices);
        Assert.Empty(list.Root.Groups); // cloud-init/ isn't a group
        Assert.Equal(("Base", "ops"), (Assert.Single(list.Profiles).Name, list.Profiles[0].User));
    }
}
