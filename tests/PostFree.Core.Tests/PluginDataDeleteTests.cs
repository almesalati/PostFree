using PostFree.Core.Plugins;

namespace PostFree.Core.Tests;

/// <summary>Deleting a plugin's data on uninstall: deferred like the uninstall, and only ever a folder directly under .data, whatever the state file says.</summary>
[Collection(PluginTestCollection.Name)]
public sealed class PluginDataDeleteTests : IDisposable
{
    const string Id = "com.example.test";
    readonly PluginTestFolder _folder = new();
    readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    PluginCatalog Catalog() => new(_folder.Root);

    /// <summary>An installed, started plugin with a file in its data folder.</summary>
    async Task<(PluginCatalog Catalog, string Data)> Installed()
    {
        var catalog = Catalog();
        Assert.True((await catalog.InstallAsync(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(id: Id)), _ct)).IsValid);
        await catalog.StartupAsync(ct: _ct);
        var data = catalog.DataFolder(Id);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), "{}");
        return (catalog, data);
    }

    void WriteState(string json)
    {
        Directory.CreateDirectory(_folder.Root);
        File.WriteAllText(Path.Combine(_folder.Root, "state.json"), json);
    }

    [Fact]
    public async Task The_data_goes_at_the_next_start_not_before()
    {
        var (catalog, data) = await Installed();

        await catalog.UninstallAsync(Id, deleteData: true, _ct);

        Assert.True(File.Exists(Path.Combine(data, "settings.json")));
        Assert.True(Assert.Single(await catalog.ScanAsync(_ct)).DeletesData);

        var report = await Catalog().StartupAsync(ct: _ct);

        Assert.Empty(report.Problems);
        Assert.Empty(report.Entries);
        Assert.False(Directory.Exists(data));
        Assert.DoesNotContain(Id, File.ReadAllText(Path.Combine(_folder.Root, "state.json")));
    }

    [Fact]
    public async Task Off_by_default_and_taking_back_the_uninstall_takes_back_the_deletion()
    {
        var (catalog, data) = await Installed();

        await catalog.UninstallAsync(Id, _ct);
        Assert.False(Assert.Single(await catalog.ScanAsync(_ct)).DeletesData);

        await catalog.UninstallAsync(Id, deleteData: true, _ct);
        await catalog.CancelUninstallAsync(Id, _ct);
        Assert.False(Assert.Single(await catalog.ScanAsync(_ct)).DeletesData);
        await Catalog().StartupAsync(ct: _ct);
        Assert.True(File.Exists(Path.Combine(data, "settings.json")));

        await catalog.UninstallAsync(Id, deleteData: true, _ct);
        await catalog.UninstallAsync(Id, deleteData: false, _ct); // asked again, and the last answer counts
        await Catalog().StartupAsync(ct: _ct);
        Assert.True(File.Exists(Path.Combine(data, "settings.json")));
    }

    [Fact]
    public async Task A_plugin_with_no_data_folder_uninstalls_cleanly()
    {
        var catalog = Catalog();
        Assert.True((await catalog.InstallAsync(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(id: Id)), _ct)).IsValid);
        await catalog.StartupAsync(ct: _ct);

        await catalog.UninstallAsync(Id, deleteData: true, _ct);
        var report = await Catalog().StartupAsync(ct: _ct);

        Assert.Empty(report.Problems);
        Assert.Empty(report.Entries);
    }

    /// <summary>Another instance may hold the data open at that start. The deletion must not be forgotten, and the plugin itself is gone by then.</summary>
    [Fact]
    public async Task Data_held_open_is_retried_at_the_next_start()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to rename a folder with an open file.");
        var (catalog, data) = await Installed();
        await catalog.UninstallAsync(Id, deleteData: true, _ct);

        using (new FileStream(Path.Combine(data, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var blocked = await Catalog().StartupAsync(ct: _ct);
            Assert.Contains(blocked.Problems, p => p.Contains("data", StringComparison.Ordinal) && p.Contains(Id, StringComparison.Ordinal));
            Assert.False(Directory.Exists(Path.Combine(_folder.Root, Id)));
            Assert.True(File.Exists(Path.Combine(data, "settings.json")));
        }

        var report = await Catalog().StartupAsync(ct: _ct);
        Assert.Empty(report.Problems);
        Assert.False(Directory.Exists(data));
    }

    /// <summary>The state file decides what gets deleted, so its names are not trusted.</summary>
    [Theory]
    [InlineData("../victim")]
    [InlineData("../../victim")]
    [InlineData(@"..\\victim")]
    [InlineData(@"..\\..\\victim")]
    [InlineData("..")]
    [InlineData("com.example/../../../victim")]
    [InlineData("victim")]
    public async Task A_tampered_id_cannot_delete_outside_the_data_folder(string tampered)
    {
        var victims = new[] { Path.Combine(_folder.Path, "victim"), Path.Combine(_folder.Root, "victim"), Path.Combine(_folder.Root, ".data", "victim") };
        foreach (var victim in victims) Directory.CreateDirectory(victim);
        WriteState($$"""{ "plugins": { "{{tampered}}": { "pendingUninstall": true, "deleteData": true } } }""");

        await Catalog().StartupAsync(ct: _ct);

        foreach (var victim in victims) Assert.True(Directory.Exists(victim), victim);
        Assert.True(Directory.Exists(Path.Combine(_folder.Root, ".data")));
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData(".data")]
    [InlineData("")]
    public async Task The_catalog_refuses_a_bad_id(string id) =>
        await Assert.ThrowsAsync<ArgumentException>(() => Catalog().UninstallAsync(id, deleteData: true, _ct));

    [Fact]
    public async Task A_deletion_without_an_uninstall_does_nothing()
    {
        var (_, data) = await Installed();
        WriteState($$"""{ "plugins": { "{{Id}}": { "enabled": true, "activeVersion": "1.0.0", "deleteData": true } } }""");

        var report = await Catalog().StartupAsync(ct: _ct);

        Assert.Single(report.Entries);
        Assert.True(File.Exists(Path.Combine(data, "settings.json")));
    }

    /// <summary>A link in the data folder goes as a link: what it points at is not the plugin's to lose.</summary>
    [Fact]
    public async Task A_linked_data_folder_loses_the_link_and_not_its_target()
    {
        var catalog = Catalog();
        Assert.True((await catalog.InstallAsync(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(id: Id)), _ct)).IsValid);
        await catalog.StartupAsync(ct: _ct);
        var victim = Path.Combine(_folder.Path, "victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(_folder.Root, ".data"));
        try { Directory.CreateSymbolicLink(catalog.DataFolder(Id), victim); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Assert.Skip("This machine does not allow creating links: " + ex.Message); }
        await catalog.UninstallAsync(Id, deleteData: true, _ct);

        await Catalog().StartupAsync(ct: _ct);

        Assert.False(Directory.Exists(catalog.DataFolder(Id)));
        Assert.True(File.Exists(Path.Combine(victim, "keep.txt")));
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0", 0)]
    [InlineData("1.0.1", "1.0.0", 1)]
    [InlineData("1.10.0", "1.9.0", 1)]
    [InlineData("2.0.0", "10.0.0", -1)]
    [InlineData("1.0.0", "1.0.0-beta", 1)]
    [InlineData("1.0.0-alpha", "1.0.0-beta", -1)]
    [InlineData("1.0.0-alpha.2", "1.0.0-alpha.10", -1)]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", -1)]
    [InlineData("1.0.0-1", "1.0.0-alpha", -1)]
    [InlineData("99999999999999999999.0.0", "1.0.0", 1)]
    public void Versions_compare_by_semantic_versioning(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(PluginVersion.Compare(a, b)));
        Assert.Equal(-expected, Math.Sign(PluginVersion.Compare(b, a)));
    }
}
