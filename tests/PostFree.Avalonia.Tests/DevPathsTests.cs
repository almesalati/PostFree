namespace PostFree.Desktop.Tests;

/// <summary>A dev build keeps its local data in the repo's git-ignored artifacts folder, not in the OS's user folders.</summary>
public sealed class DevPathsTests
{
    [Fact]
    public void A_dev_build_uses_the_repo_artifacts_folder()
    {
        var artifacts = Assert.IsType<string>(DevPaths.Artifacts);
        Assert.Equal("artifacts", Path.GetFileName(artifacts));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(artifacts)!, "PostFree.slnx")));
        Assert.StartsWith(artifacts, Program.WorkspacesPath, StringComparison.Ordinal);
    }

    [Fact]
    public void The_override_wins_then_artifacts_then_the_users_folder()
    {
        var artifacts = Path.Combine("repo", "artifacts");
        Assert.Equal("custom", Program.ResolveAppData("custom", artifacts));
        Assert.Equal(Path.Combine(artifacts, "appdata"), Program.ResolveAppData(null, artifacts));
    }

    [Fact]
    public void The_users_folder_is_renamed_from_its_old_name_once()
    {
        var root = Path.Combine(DevPaths.Artifacts!, "pf-appdata-" + Guid.NewGuid().ToString("N"));
        var current = Path.Combine(root, "PostFree");
        var old = Path.Combine(root, "PostFree.Avalonia");
        try
        {
            Assert.Equal(current, Program.ResolveAppData(null, null, root)); // a new user
            Directory.CreateDirectory(Path.Combine(old, "plugins"));
            File.WriteAllText(Path.Combine(old, "settings.json"), "mine");

            Assert.Equal(current, Program.ResolveAppData(null, null, root));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(current, "settings.json")));
            Assert.True(Directory.Exists(Path.Combine(current, "plugins")));
            Assert.False(Directory.Exists(old));

            Directory.CreateDirectory(old); // an older version ran again: the current settings stay in use
            Assert.Equal(current, Program.ResolveAppData(null, null, root));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(current, "settings.json")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
