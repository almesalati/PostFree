using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using PostFree.Core.Plugins;
using PostFree.Plugins;

namespace PostFree.Core.Tests;

/// <summary>The postfree-plugin command run as a process: the same verdict as the installer, the warnings past it, and pack.</summary>
[Collection(PluginTestCollection.Name)]
public sealed class PluginToolTests : IDisposable
{
    readonly PluginTestFolder _folder = new();
    readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    static (int ExitCode, string Output) Tool(params string[] arguments)
    {
        var dll = typeof(PluginToolTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "PluginToolDll").Value!;
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(Path.GetFullPath(dll));
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    string Good(string contributions = PluginTestKit.AllContributions, string entryType = "FullPlugin") =>
        PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(contributions: contributions, entryType: entryType));

    /// <summary>A build output: the package unpacked into a folder.</summary>
    string Unpacked(string package)
    {
        var folder = Path.Combine(_folder.Path, Guid.NewGuid().ToString("N"));
        ZipFile.ExtractToDirectory(package, folder);
        return folder;
    }

    /// <summary>A minimal real assembly: one public type with a public constructor and no IPlugin, as a compiler would never choose to produce but metadata allows.</summary>
    static byte[] BuildAssembly(string name, Version? contract = null, string typeName = "Entry")
    {
        var metadata = new MetadataBuilder();
        var mvid = metadata.GetOrAddGuid(Guid.NewGuid());
        metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), mvid, default, default);
        metadata.AddAssembly(metadata.GetOrAddString(name), new Version(1, 0, 0, 0), default, default, default, AssemblyHashAlgorithm.None);
        var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(10, 0, 0, 0), default, default, default, default);
        if (contract is not null) metadata.AddAssemblyReference(metadata.GetOrAddString("PostFree.Plugins.Abstractions"), contract, default, default, default, default);
        var objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Class, metadata.GetOrAddString("Example"), metadata.GetOrAddString(typeName), objectType, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);
        return image.ToArray();
    }

    /// <summary>A package around an assembly from <see cref="BuildAssembly"/>, with its deps file so that nothing else warns.</summary>
    string PackageOf(string assemblyName, byte[] assembly, string manifestEntryType = "Example.Entry", string contributions = "{}", Action<ZipArchive>? extra = null)
    {
        var path = Path.Combine(_folder.Path, Guid.NewGuid().ToString("N") + ".pfplugin");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        PluginTestKit.Text(zip, "plugin.json", PluginTestKit.Manifest(entryAssembly: assemblyName + ".dll", entryType: manifestEntryType, contributions: contributions));
        using (var stream = zip.CreateEntry(assemblyName + ".dll").Open()) stream.Write(assembly);
        PluginTestKit.Text(zip, assemblyName + ".deps.json", "{}");
        extra?.Invoke(zip);
        return path;
    }

    [Fact]
    public void A_good_plugin_passes()
    {
        var package = Good();
        var (exit, output) = Tool("validate", package);
        Assert.True(exit == 0, output);
        Assert.Contains("Passed: the app would install this.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("warning:", output, StringComparison.Ordinal);
        Assert.Contains(PluginAudit.RegistrationLimit, output, StringComparison.Ordinal); // says what it can't check

        var (fromFolder, folderOutput) = Tool("validate", Unpacked(package), "--strict");
        Assert.True(fromFolder == 0, folderOutput);
    }

    public static TheoryData<string, string> BadManifests => new()
    {
        { "an id that isn't reverse-DNS", PluginTestKit.Manifest(id: "NotAnId") },
        { "a version that isn't one", PluginTestKit.Manifest(version: "one") },
        { "another contract major", PluginTestKit.Manifest(apiVersion: "99.0") },
        { "a contract minor above this one", PluginTestKit.Manifest(apiVersion: "1.999") },
        { "an entry assembly that isn't there", PluginTestKit.Manifest(entryAssembly: "Missing.dll") },
        { "a bad contribution", PluginTestKit.Manifest(contributions: """{ "commands": [{ "id": "bad id", "title": "" }] }""") },
        { "not JSON", "{ nope" },
    };

    /// <summary>What matters most: the same refusal as the app's own installer, word for word, from a package and from a folder.</summary>
    [Theory]
    [MemberData(nameof(BadManifests))]
    public async Task A_refusal_matches_the_installer(string what, string manifest)
    {
        var package = PluginTestKit.StubPackage(_folder.Path, manifest);
        var installed = await new PluginCatalog(_folder.Root).InstallAsync(package, _ct);
        Assert.False(installed.IsValid, what);

        var (exit, output) = Tool("validate", package);
        Assert.Equal(1, exit);
        Assert.Contains("Refused", output, StringComparison.Ordinal);
        Assert.All(installed.Errors, error => Assert.Contains("error: " + error, output, StringComparison.Ordinal));

        var (folderExit, folderOutput) = Tool("validate", Unpacked(package));
        Assert.Equal(1, folderExit);
        Assert.All(installed.Errors, error => Assert.Contains("error: " + error, folderOutput, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unsafe_package_is_refused_as_the_installer_refuses_it()
    {
        var package = PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(), zip => PluginTestKit.Text(zip, "../outside.txt", "x"));
        var installed = await new PluginCatalog(_folder.Root).InstallAsync(package, _ct);
        var (exit, output) = Tool("validate", package);
        Assert.Equal(1, exit);
        Assert.All(installed.Errors, error => Assert.Contains("error: " + error, output, StringComparison.Ordinal));
    }

    [Fact]
    public void Wrong_arguments_and_missing_paths_say_so()
    {
        Assert.Equal(2, Tool().ExitCode);
        Assert.Equal(2, Tool("frobnicate", "x").ExitCode);
        Assert.Equal(2, Tool("validate").ExitCode);
        var (exit, output) = Tool("validate", Path.Combine(_folder.Path, "nope"));
        Assert.Equal(1, exit);
        Assert.Contains("neither a folder nor a file", output, StringComparison.Ordinal);
    }

    /// <summary>The installer takes all of these, and all of them fail later. Warnings don't fail the run unless asked.</summary>
    [Fact]
    public void Warnings_cover_the_entry_type_and_fail_only_when_strict()
    {
        var notAPlugin = Good(contributions: "{}", entryType: "NotAPlugin");
        var (exit, output) = Tool("validate", notAPlugin);
        Assert.True(exit == 0, output);
        Assert.Contains($"does not implement {nameof(IPlugin)}", output, StringComparison.Ordinal);
        Assert.Contains("may fail later", output, StringComparison.Ordinal);
        Assert.Equal(1, Tool("validate", notAPlugin, "--strict").ExitCode);

        Assert.Contains("is not in the entry assembly", Tool("validate", Good(contributions: "{}", entryType: "NoSuchType")).Output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_entry_assembly_that_is_not_dotnet_is_reported()
    {
        var (exit, output) = Tool("validate", PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest()));
        Assert.Equal(0, exit);
        Assert.Contains("is not a .NET assembly", output, StringComparison.Ordinal);
    }

    /// <summary>Registration runs in plugin code, so this is text in the assembly and not proof, and the output says so.</summary>
    [Fact]
    public void A_declared_id_absent_from_the_code_is_probably_not_registered()
    {
        var contributions = """{ "panes": [{ "id": "say", "title": "In the code" }, { "id": "never-in-the-code", "title": "Not in the code" }] }""";
        var output = Tool("validate", Good(contributions: contributions)).Output;
        Assert.Contains("Pane 'never-in-the-code' is declared", output, StringComparison.Ordinal);
        Assert.DoesNotContain("'say'", output, StringComparison.Ordinal);
    }

    /// <summary>The tool has no list of fields or kinds: it goes through the manifest model, so what the model gains, the tool checks.</summary>
    [Fact]
    public async Task Every_kind_the_manifest_has_gets_both_checks()
    {
        var kinds = typeof(PluginContributions).GetProperties().Where(p => p.PropertyType.IsGenericType).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).ToList();
        Assert.True(kinds.Count >= 10, string.Join(", ", kinds));
        foreach (var kind in kinds)
        {
            // A contribution with a bad id is refused in the installer's words.
            var bad = PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(contributions: $$"""{ "{{kind}}": [{ "id": "bad id", "title": "x", "fileExtensions": [".x"], "contentTypes": ["text/plain"], "description": "x" }] }"""));
            var installed = await new PluginCatalog(_folder.Root).InstallAsync(bad, _ct);
            Assert.Contains(installed.Errors, e => e.Field == $"contributions.{kind}[0].id");
            var (exit, output) = Tool("validate", bad);
            Assert.Equal(1, exit);
            Assert.All(installed.Errors, error => Assert.Contains("error: " + error, output, StringComparison.Ordinal));

            // A good one that the code never mentions is reported.
            var absent = Good(contributions: $$"""{ "{{kind}}": [{ "id": "never-in-the-code", "title": "Tools/x", "fileExtensions": [".x"], "contentTypes": ["text/plain"], "description": "x" }] }""");
            var warned = Tool("validate", absent).Output;
            Assert.DoesNotContain("error:", warned, StringComparison.Ordinal);
            Assert.Contains("'never-in-the-code' is declared", warned, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("PostFree.Core")]
    [InlineData("AvaloniaEdit")]
    [InlineData("Avalonia.MyAddOn")] // the load context's shared prefix: resolved from the app whenever it has that name
    public void An_entry_assembly_named_like_one_of_the_app_is_reported(string name)
    {
        var output = Tool("validate", PackageOf(name, BuildAssembly(name, new(1, 0, 0, 0)))).Output;
        Assert.Contains($"The assembly name '{name}'", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_private_library_the_app_also_has_is_fine_but_a_copy_of_a_shared_one_is_not()
    {
        var package = PackageOf("Example.Mine", BuildAssembly("Example.Mine", new(1, 0, 0, 0)), extra: zip =>
        {
            using (var stream = zip.CreateEntry("Npgsql.dll").Open()) stream.Write(BuildAssembly("Npgsql")); // private: a load context may have its own
            using (var stream = zip.CreateEntry("Avalonia.Base.dll").Open()) stream.Write(BuildAssembly("Avalonia.Base"));
        });
        var output = Tool("validate", package).Output;
        Assert.DoesNotContain("Npgsql", output, StringComparison.Ordinal);
        Assert.Contains("'Avalonia.Base.dll' is Avalonia.Base, which the app supplies", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_contract_reference_newer_than_this_app_is_reported()
    {
        var newer = Tool("validate", PackageOf("Example.Newer", BuildAssembly("Example.Newer", new(1, 999, 0, 0)))).Output;
        Assert.Contains("compiled against contract 1.999, newer than this app's", newer, StringComparison.Ordinal);
        Assert.Contains("apiVersion: says", newer, StringComparison.Ordinal);

        var current = Tool("validate", PackageOf("Example.Current", BuildAssembly("Example.Current", typeof(IPlugin).Assembly.GetName().Version))).Output;
        Assert.DoesNotContain("newer than this app", current, StringComparison.Ordinal);

        var none = Tool("validate", PackageOf("Example.None", BuildAssembly("Example.None"))).Output;
        Assert.Contains("does not reference PostFree.Plugins.Abstractions", none, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_deps_file_is_reported()
    {
        var withoutDeps = PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(), file => !file.EndsWith(".deps.json", StringComparison.Ordinal));
        Assert.Contains("EnableDynamicLoading", Tool("validate", withoutDeps).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pack_writes_a_package_the_app_installs()
    {
        var folder = Unpacked(Good());
        var into = Path.Combine(_folder.Path, "out");

        var (exit, output) = Tool("pack", folder, "-o", into);
        Assert.True(exit == 0, output);
        var package = Path.Combine(into, "com.example.test-1.0.0.pfplugin");
        Assert.True(File.Exists(package), output);
        Assert.True((await new PluginCatalog(_folder.Root).InstallAsync(package, _ct)).IsValid);

        var named = Path.Combine(_folder.Path, "named.pfplugin");
        Assert.Equal(0, Tool("pack", folder, "-o", named).ExitCode);
        Assert.True(File.Exists(named));
    }

    [Fact]
    public void Pack_writes_nothing_when_the_app_would_refuse()
    {
        var folder = Unpacked(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(id: "NotAnId")));
        var into = Path.Combine(_folder.Path, "out");
        var (exit, output) = Tool("pack", folder, "-o", into);
        Assert.Equal(1, exit);
        Assert.Contains("error: id:", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(into));

        var warned = Unpacked(Good(contributions: "{}", entryType: "NotAPlugin"));
        Assert.Equal(1, Tool("pack", warned, "-o", into, "--strict").ExitCode);
        Assert.False(Directory.Exists(into));
    }

    [Fact]
    public void Pack_refuses_to_write_into_the_folder_it_packs()
    {
        var folder = Unpacked(Good());
        var (exit, output) = Tool("pack", folder, "-o", Path.Combine(folder, "nested", "x.pfplugin"));
        Assert.Equal(1, exit);
        Assert.Contains("inside the folder being packed", output, StringComparison.Ordinal);
    }

    /// <summary>The limits are the installer's, with the installer's words, and a folder over them is not zipped first.</summary>
    [Fact]
    public async Task A_folder_is_held_to_the_package_limits()
    {
        var folder = Unpacked(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(), zip => PluginTestKit.Text(zip, "more.txt", new string('x', 1000))));
        var package = Path.Combine(_folder.Path, "limited.pfplugin");

        var entries = await PluginPackage.PackFolderAsync(folder, package, new() { MaxEntries = 2 }, ct: _ct);
        Assert.Contains("the limit is 2", entries.Errors.Single().Message, StringComparison.Ordinal);
        var bytes = await PluginPackage.PackFolderAsync(folder, package, new() { MaxTotalBytes = 100 }, ct: _ct);
        Assert.Contains("the limit is 100", bytes.Errors.Single().Message, StringComparison.Ordinal);
        Assert.False(File.Exists(package));

        var manifest = await PluginPackage.PackFolderAsync(folder, package, new() { MaxManifestBytes = 10 }, ct: _ct);
        Assert.Contains(manifest.Errors, e => e.Field == PluginManifest.FileName);
    }

    [Fact]
    public async Task A_link_in_a_folder_is_refused_and_not_followed()
    {
        var folder = Unpacked(Good());
        var victim = Path.Combine(_folder.Path, "victim");
        Directory.CreateDirectory(victim);
        await File.WriteAllTextAsync(Path.Combine(victim, "secret.txt"), "secret", _ct);
        try { Directory.CreateSymbolicLink(Path.Combine(folder, "linked"), victim); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Assert.Skip("This machine does not allow creating links: " + ex.Message); }

        var (exit, output) = Tool("validate", folder);
        Assert.Equal(1, exit);
        Assert.Contains("symbolic links are not allowed", output, StringComparison.Ordinal);
    }
}
