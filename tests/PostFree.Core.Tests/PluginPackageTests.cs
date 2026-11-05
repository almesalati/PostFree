using System.IO.Compression;
using PostFree.Core.Plugins;

namespace PostFree.Core.Tests;

[Collection(PluginTestCollection.Name)]
public sealed class PluginPackageTests : IDisposable
{
    readonly PluginTestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    string Evil(Action<ZipArchive> extra) => PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(), extra);

    void AssertNothingInstalled()
    {
        Assert.False(Directory.Exists(Path.Combine(_folder.Root, "com.example.test")));
        Assert.False(File.Exists(Path.Combine(_folder.Root, "state.json")));
        if (Directory.Exists(Path.Combine(_folder.Root, ".staging"))) Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_folder.Root, ".staging")));
    }

    async Task AssertRejected(string package, string fieldContains, PluginPackageLimits? limits = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var inspection = await PluginPackage.InspectAsync(package, limits, ct);
        Assert.False(inspection.IsValid);
        Assert.Contains(inspection.Errors, e => e.Field.Contains(fieldContains, StringComparison.Ordinal));

        var installed = await new PluginCatalog(_folder.Root, limits).InstallAsync(package, ct);
        Assert.False(installed.IsValid);
        AssertNothingInstalled();
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("a/../../evil.dll")]
    [InlineData("a/../evil.dll")]
    [InlineData("..\\evil.dll")]
    [InlineData("a\\..\\..\\evil.dll")]
    [InlineData("/etc/evil.dll")]
    [InlineData("\\evil.dll")]
    [InlineData("C:/evil.dll")]
    [InlineData("C:\\evil.dll")]
    [InlineData("\\\\server\\share\\evil.dll")]
    [InlineData("a/./b.dll")]
    [InlineData("a//b.dll")]
    [InlineData("evil.dll:stream")]
    [InlineData("nul")]
    [InlineData("sub/con.txt")]
    [InlineData("dot.")]
    [InlineData("space ")]
    [InlineData("bad\u0001name")]
    [InlineData("star*.dll")]
    public async Task Unsafe_entry_paths_are_rejected(string name) =>
        await AssertRejected(Evil(zip => PluginTestKit.Text(zip, name, "x")), "package entry");

    [Theory]
    [InlineData(0xA1FF << 16)]
    [InlineData(0x400)]
    public async Task Symlinks_are_rejected(int attributes) =>
        await AssertRejected(Evil(zip =>
        {
            var link = zip.CreateEntry("link");
            link.ExternalAttributes = attributes;
            using var stream = link.Open();
            stream.Write("/etc/passwd"u8);
        }), "package entry");

    [Fact]
    public async Task A_regular_unix_file_is_not_mistaken_for_a_link()
    {
        var package = Evil(zip =>
        {
            var file = zip.CreateEntry("tool.sh");
            file.ExternalAttributes = 0x81ED << 16;
            using var stream = file.Open();
            stream.Write("x"u8);
        });
        Assert.True((await PluginPackage.InspectAsync(package, ct: TestContext.Current.CancellationToken)).IsValid);
    }

    [Theory]
    [InlineData("again.dll", "again.dll")]
    [InlineData("again.dll", "AGAIN.DLL")]
    [InlineData("sub/a.dll", "sub\\a.dll")]
    public async Task Two_entries_for_one_file_are_rejected(string first, string second) =>
        await AssertRejected(Evil(zip =>
        {
            PluginTestKit.Text(zip, first, "good");
            PluginTestKit.Text(zip, second, "bad");
        }), "package entry");

    [Fact]
    public async Task Too_many_entries_are_rejected() =>
        await AssertRejected(Evil(zip =>
        {
            for (var i = 0; i < 4; i++) PluginTestKit.Text(zip, $"f{i}.txt", "x");
        }), "package", new() { MaxEntries = 5 });

    [Fact]
    public async Task Too_many_uncompressed_bytes_are_rejected() =>
        await AssertRejected(Evil(zip =>
        {
            using var stream = zip.CreateEntry("zeros.bin").Open();
            stream.Write(new byte[64 * 1024]);
        }), "package", new() { MaxTotalBytes = 32 * 1024 });

    [Fact]
    public async Task An_oversized_manifest_is_rejected() =>
        await AssertRejected(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest()), "plugin.json", new() { MaxManifestBytes = 10 });

    /// <summary>The bomb that passes the declared-size checks: the central directory says one byte, the data inflates to far more. Whichever of the
    /// runtime's inflater and our counted copy stops it, no more than the declared size may reach the disk.</summary>
    [Fact]
    public async Task An_entry_cannot_write_more_than_its_declared_size()
    {
        var package = Evil(zip =>
        {
            using var stream = zip.CreateEntry("bomb.bin").Open();
            stream.Write(new byte[256 * 1024]);
        });
        PatchDeclaredSize(package, "bomb.bin", 1);

        await new PluginCatalog(_folder.Root).InstallAsync(package, TestContext.Current.CancellationToken);

        foreach (var file in Directory.EnumerateFiles(_folder.Root, "bomb.bin", SearchOption.AllDirectories))
            Assert.True(new FileInfo(file).Length <= 1);
    }

    /// <summary>Passes inspection, which does not read this entry, and fails halfway through unpacking.</summary>
    [Fact]
    public async Task A_failure_while_unpacking_leaves_nothing_behind()
    {
        var package = Evil(zip =>
        {
            using var stream = zip.CreateEntry("bad.bin").Open();
            stream.Write(new byte[64 * 1024]);
        });
        CorruptData(package, "bad.bin");
        var ct = TestContext.Current.CancellationToken;
        Assert.True((await PluginPackage.InspectAsync(package, ct: ct)).IsValid);

        var result = await new PluginCatalog(_folder.Root).InstallAsync(package, ct);

        Assert.False(result.IsValid);
        AssertNothingInstalled();
    }

    /// <summary>Overwrites the start of an entry's compressed data with an invalid deflate block.</summary>
    static void CorruptData(string zipPath, string entryName)
    {
        var bytes = File.ReadAllBytes(zipPath);
        var name = System.Text.Encoding.UTF8.GetBytes(entryName);
        for (var i = 0; i < bytes.Length - 30; i++)
        {
            if (bytes[i] != 'P' || bytes[i + 1] != 'K' || bytes[i + 2] != 3 || bytes[i + 3] != 4) continue;
            var nameLength = BitConverter.ToUInt16(bytes, i + 26);
            if (!bytes.AsSpan(i + 30, nameLength).SequenceEqual(name)) continue;
            bytes.AsSpan(i + 30 + nameLength + BitConverter.ToUInt16(bytes, i + 28), 8).Fill(0xFF);
            File.WriteAllBytes(zipPath, bytes);
            return;
        }
        throw new InvalidOperationException("Entry not found.");
    }

    /// <summary>Rewrites an entry's uncompressed size in the central directory, which is what a reader trusts.</summary>
    static void PatchDeclaredSize(string zipPath, string entryName, int size)
    {
        var bytes = File.ReadAllBytes(zipPath);
        var name = System.Text.Encoding.UTF8.GetBytes(entryName);
        for (var i = 0; i < bytes.Length - 46; i++)
        {
            if (bytes[i] != 'P' || bytes[i + 1] != 'K' || bytes[i + 2] != 1 || bytes[i + 3] != 2) continue;
            var nameLength = BitConverter.ToUInt16(bytes, i + 28);
            if (!bytes.AsSpan(i + 46, nameLength).SequenceEqual(name)) continue;
            BitConverter.TryWriteBytes(bytes.AsSpan(i + 24), size);
            File.WriteAllBytes(zipPath, bytes);
            return;
        }
        throw new InvalidOperationException("Entry not found.");
    }

    [Fact]
    public async Task A_package_needs_a_manifest_at_its_root()
    {
        var path = Path.Combine(_folder.Path, "no-manifest.pfplugin");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) PluginTestKit.Text(zip, "sub/plugin.json", PluginTestKit.Manifest());
        await AssertRejected(path, "package");
    }

    [Fact]
    public async Task A_package_needs_its_entry_assembly()
    {
        var path = Path.Combine(_folder.Path, "no-entry.pfplugin");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) PluginTestKit.Text(zip, "plugin.json", PluginTestKit.Manifest());
        await AssertRejected(path, "entryAssembly");
    }

    [Fact]
    public async Task A_bad_manifest_keeps_its_field_errors() =>
        await AssertRejected(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(id: "nodots")), "id");

    [Fact]
    public async Task A_file_that_is_not_a_zip_is_an_error_not_an_exception()
    {
        var path = Path.Combine(_folder.Path, "junk.pfplugin");
        await File.WriteAllTextAsync(path, "this is not a zip", TestContext.Current.CancellationToken);
        await AssertRejected(path, "package");
    }

    [Fact]
    public async Task A_missing_file_is_an_error_not_an_exception() =>
        await AssertRejected(Path.Combine(_folder.Path, "gone.pfplugin"), "package");

    [Fact]
    public async Task Inspecting_shows_the_manifest_and_the_unsigned_warning_and_writes_nothing()
    {
        var package = PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(contributions: PluginTestKit.OneCommand), zip => PluginTestKit.Text(zip, "sub/data.txt", "12345"));

        var inspection = await PluginPackage.InspectAsync(package, ct: TestContext.Current.CancellationToken);

        Assert.True(inspection.IsValid);
        Assert.Equal("com.example.test", inspection.Manifest!.Id);
        Assert.Equal(3, inspection.FileCount);
        Assert.Contains(inspection.Warnings, w => w.Contains("not signed", StringComparison.Ordinal));
        Assert.False(Directory.Exists(_folder.Root));
    }

    [Fact]
    public async Task An_incompatible_package_can_be_inspected_but_not_installed()
    {
        var ct = TestContext.Current.CancellationToken;
        var package = PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(apiVersion: "99.0"));

        Assert.True((await PluginPackage.InspectAsync(package, ct: ct)).IsValid);
        var installed = await new PluginCatalog(_folder.Root).InstallAsync(package, ct);

        Assert.Equal("apiVersion", Assert.Single(installed.Errors).Field);
        AssertNothingInstalled();
    }

    [Fact]
    public async Task Install_unpacks_nested_files_with_no_temp_folder_left()
    {
        var package = PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(), zip =>
        {
            zip.CreateEntry("empty-folder/");
            PluginTestKit.Text(zip, "runtimes/win-x64/native/lib.dll", "native");
        });

        var result = await new PluginCatalog(_folder.Root).InstallAsync(package, TestContext.Current.CancellationToken);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        var installed = Path.Combine(_folder.Root, "com.example.test", "1.0.0");
        Assert.Equal("native", File.ReadAllText(Path.Combine(installed, "runtimes", "win-x64", "native", "lib.dll")));
        Assert.True(Directory.Exists(Path.Combine(installed, "empty-folder")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_folder.Root, ".staging")));
    }

    /// <summary>The first version stays usable whatever happens to the second.</summary>
    [Fact]
    public async Task A_failed_update_leaves_the_installed_version_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new PluginCatalog(_folder.Root);
        Assert.True((await catalog.InstallAsync(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest()), ct)).IsValid);
        await catalog.StartupAsync(ct: ct);
        var state = File.ReadAllText(Path.Combine(_folder.Root, "state.json"));

        var bad = PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(version: "2.0.0"), zip =>
        {
            using var stream = zip.CreateEntry("bad.bin").Open();
            stream.Write(new byte[64 * 1024]);
        });
        CorruptData(bad, "bad.bin");
        Assert.False((await catalog.InstallAsync(bad, ct)).IsValid);

        Assert.False(Directory.Exists(Path.Combine(_folder.Root, "com.example.test", "2.0.0")));
        Assert.True(File.Exists(Path.Combine(_folder.Root, "com.example.test", "1.0.0", "plugin.json")));
        Assert.Equal(state, File.ReadAllText(Path.Combine(_folder.Root, "state.json")));
    }

    [Fact]
    public async Task The_same_version_cannot_be_installed_twice()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new PluginCatalog(_folder.Root);
        var package = PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest());
        Assert.True((await catalog.InstallAsync(package, ct)).IsValid);

        Assert.Equal("version", Assert.Single((await catalog.InstallAsync(package, ct)).Errors).Field);
        await catalog.StartupAsync(ct: ct);
        Assert.Equal("version", Assert.Single((await catalog.InstallAsync(package, ct)).Errors).Field);
    }

    [Fact]
    public async Task An_interrupted_install_does_not_block_the_next_one()
    {
        var orphan = Path.Combine(_folder.Root, "com.example.test", "1.0.0");
        Directory.CreateDirectory(orphan);
        await File.WriteAllTextAsync(Path.Combine(orphan, "stale.txt"), "x", TestContext.Current.CancellationToken);

        var result = await new PluginCatalog(_folder.Root).InstallAsync(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest()), TestContext.Current.CancellationToken);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.False(File.Exists(Path.Combine(orphan, "stale.txt")));
        Assert.True(File.Exists(Path.Combine(orphan, "plugin.json")));
    }
}
