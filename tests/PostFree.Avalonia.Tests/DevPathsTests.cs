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
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Program.AppDataFolder), Program.ResolveAppData(null, null));
    }
}
