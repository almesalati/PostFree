using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Plugins;
using PostFree.Core.Tests;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>--plugin-dev: the one way a plugin loads from outside the installed location. Command line only, nothing remembered, the build folder left free, an installed plugin left alone.</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class PluginDevelopmentTests : IDisposable
{
    readonly PluginShellKit _kit = new();

    string DevRoot => PluginDevelopment.RootFor(_kit.Root);

    public void Dispose() => _kit.Dispose();

    /// <summary>A build output: the real test plugin as a folder.</summary>
    string BuildFolder(string id, string entryType = "ShellPlugin", string contributions = PluginShellKit.Full, string version = "1.0.0")
    {
        var folder = Path.Combine(_kit.Folder, "build-" + Guid.NewGuid().ToString("N"));
        ZipFile.ExtractToDirectory(_kit.Package(id, entryType, contributions, version), folder);
        return folder;
    }

    Task<PluginService> StartAsync(bool safeMode = false, params string[] folders)
    {
        _kit.Reset();
        return StartCoreAsync(safeMode, folders);
    }

    async Task<PluginService> StartCoreAsync(bool safeMode, string[] folders) =>
        PluginService.Current = await PluginService.StartAsync(_kit.Root, safeMode, PluginHostBridge.Instance, folders);

    [Fact]
    public Task Loads_without_consent_from_a_copy_so_the_build_can_be_rebuilt_while_it_runs() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var build = BuildFolder(id);

        var service = await StartAsync(false, build);

        var entry = Assert.Single(service.Active);
        Assert.Equal(id, entry.Id);
        Assert.Equal(build, entry.Development?.SourceFolder);
        Assert.StartsWith(DevRoot, entry.Directory, StringComparison.OrdinalIgnoreCase);
        Assert.False(PluginShellKit.Loaded(id)); // manifests only, as for any plugin, until first use

        var activation = await service.Runtime.ActivateAsync(id, TestContext.Current.CancellationToken);
        Assert.True(activation.Succeeded, activation.Fault);
        Assert.True(PluginShellKit.Loaded(id));
        var loaded = System.Runtime.Loader.AssemblyLoadContext.All.Single(c => c.Name == "plugin:" + id).Assemblies.Single(a => a.GetName().Name == "PostFree.Plugins.TestPlugin");
        Assert.StartsWith(DevRoot, loaded.Location, StringComparison.OrdinalIgnoreCase);

        // What a rebuild does, with the plugin loaded and running.
        var dll = Path.Combine(build, "PostFree.Plugins.TestPlugin.dll");
        File.WriteAllBytes(dll, File.ReadAllBytes(dll));
        File.Delete(dll);
        Assert.False(File.Exists(dll));
    });

    [Fact]
    public Task Nothing_is_written_that_a_later_run_could_read() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var build = BuildFolder(id);
        var service = await StartAsync(false, build);
        Assert.True((await service.Runtime.ActivateAsync(id, TestContext.Current.CancellationToken)).Succeeded);
        service.Runtime.NotifyShutdown();

        // No plugins folder and no state file: the catalog never heard of it. Neither the id nor the build's path is anywhere but the copy's own files.
        Assert.False(Directory.Exists(_kit.Root));
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(_kit.Root)!, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(build, StringComparison.OrdinalIgnoreCase) && Path.GetExtension(f) is ".json" or ".txt"))
            Assert.DoesNotContain(build, File.ReadAllText(file), StringComparison.OrdinalIgnoreCase);

        // The next start without the flag has no such plugin.
        var next = await StartAsync();
        Assert.Empty(next.Startup.Entries);
        Assert.Empty(await next.Catalog.ScanAsync(TestContext.Current.CancellationToken));
    });

    [Fact]
    public Task A_workspace_cannot_cause_it() => Sta.Run(async () =>
    {
        // The most a workspace could hold: a real plugin at its root and in .postfree, and the flag and the folder in every file the app reads from it.
        var id = PluginShellKit.NewId();
        var workspace = Path.Combine(_kit.Folder, "workspace");
        Core.Storage.WorkspaceStore.Create(workspace, "Hostile");
        var flag = JsonSerializer.Serialize(new[] { PluginService.DevelopmentFlag, workspace });
        ZipFile.ExtractToDirectory(_kit.Package(id), workspace, overwriteFiles: true);
        var local = Path.Combine(workspace, ".postfree");
        Directory.CreateDirectory(local);
        ZipFile.ExtractToDirectory(_kit.Package(id), Path.Combine(local, "plugins"));
        foreach (var name in new[] { "settings.json", "args.json", "plugins.json" }) await File.WriteAllTextAsync(Path.Combine(local, name), flag, TestContext.Current.CancellationToken);

        await StartAsync();
        var (main, window) = await PluginShellKit.OpenWindowAsync(workspace);
        Assert.NotNull(main.Workspace);

        Assert.Empty(PluginService.Current!.Startup.Entries);
        Assert.False(PluginShellKit.Loaded(id));
        Assert.False(Directory.Exists(DevRoot));
        await main.Extensions.RefreshAsync();
        Assert.Empty(main.Extensions.Plugins);
        Assert.Null(main.Extensions.DevelopmentBanner);
        await PluginShellKit.CloseAsync(window);
    });

    /// <summary>The source of the rule: settings have nowhere to keep it, and the only path to the loader starts at the process's own arguments. A new caller has to come through here.</summary>
    [Fact]
    public void Only_the_command_line_reaches_the_loader()
    {
        Assert.DoesNotContain(typeof(AppSettings).GetProperties(), p => p.Name.Contains("Development", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("PluginDev", StringComparison.OrdinalIgnoreCase));

        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo!.FullName, "PostFree.slnx"))) repo = repo.Parent;
        var sources = new[] { "src/PostFree.Avalonia", "src/PostFree.Core", "src/PostFree.Desktop/ViewModels" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(repo.FullName, folder), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(file => (Name: Path.GetFileName(file), Text: File.ReadAllText(file)))
            .ToList();
        string[] Using(string text) => [.. sources.Where(s => s.Text.Contains(text, StringComparison.Ordinal)).Select(s => s.Name).Order(StringComparer.Ordinal)];

        Assert.Equal(["PluginService.cs"], Using("PluginDevelopment.LoadAsync"));
        Assert.Equal(["PluginService.Shell.cs"], Using("DevelopmentFolders("));
        Assert.Equal(["App.axaml.cs", "PluginService.Shell.cs"], Using("BeginStartup("));
        Assert.Contains(sources.Single(s => s.Name == "App.axaml.cs").Text.Split('\n'), line => line.Contains("PluginService.BeginStartup(", StringComparison.Ordinal) && line.Contains("desktop.Args", StringComparison.Ordinal));
    }

    [Fact]
    public Task Goes_through_the_flag_when_started_as_the_app_starts_it() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var build = BuildFolder(id);
        _kit.Reset();
        PluginService.BeginStartup(_kit.Root, ["--perf", PluginService.DevelopmentFlag, build]);
        await PluginService.Ready;
        Assert.Equal(id, Assert.Single(PluginService.Current!.Active).Id);

        _kit.Reset();
        PluginService.BeginStartup(_kit.Root, ["--perf"]);
        await PluginService.Ready;
        Assert.Empty(PluginService.Current!.Active);
    });

    [Fact]
    public Task Safe_mode_wins() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var build = BuildFolder(id);

        var service = await StartAsync(safeMode: true, build);

        Assert.Empty(service.Startup.Entries);
        Assert.Empty(service.Active);
        Assert.Contains(service.Startup.Problems, p => p.Contains(PluginService.DevelopmentFlag, StringComparison.Ordinal) && p.Contains(PluginService.SafeModeFlag, StringComparison.Ordinal));
        Assert.False(Directory.Exists(DevRoot)); // not even a copy
        Assert.False((await service.Runtime.ActivateAsync(id, TestContext.Current.CancellationToken)).Succeeded);
    });

    [Fact]
    public Task An_installed_plugin_of_that_id_loses_for_the_run_and_stays_untouched() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var installed = new PluginCatalog(_kit.Root);
        await installed.SetEnabledAsync(id, false, TestContext.Current.CancellationToken); // a state a run with the flag must not undo
        var dataFile = Path.Combine(installed.DataFolder(id), "installed-data.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(dataFile)!);
        await File.WriteAllTextAsync(dataFile, "installed", TestContext.Current.CancellationToken);

        (string Path, byte[] Bytes)[] Snapshot() => [.. Directory.EnumerateFiles(_kit.Root, "*", SearchOption.AllDirectories).Select(f => (f, File.ReadAllBytes(f)))];
        var before = Snapshot();

        var service = await StartAsync(false, BuildFolder(id, version: "2.0.0"));

        var entry = Assert.Single(service.Active);
        Assert.Equal("2.0.0", entry.Version);
        Assert.Equal("1.0.0", entry.Development?.ReplacesInstalledVersion);
        var activation = await service.Runtime.ActivateAsync(id, TestContext.Current.CancellationToken);
        Assert.True(activation.Succeeded, activation.Fault);
        service.Runtime.NotifyShutdown();

        var after = Snapshot();
        Assert.Equal(before.Select(f => f.Path), after.Select(f => f.Path));
        Assert.All(before.Zip(after), pair => Assert.Equal(pair.First.Bytes, pair.Second.Bytes));
        Assert.Equal(PluginState.Disabled, Assert.Single(await new PluginCatalog(_kit.Root).ScanAsync(TestContext.Current.CancellationToken)).State);
    });

    [Fact]
    public Task Its_data_folder_is_its_own_and_outlives_the_copy() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var service = await StartAsync(false, BuildFolder(id));
        var development = Assert.Single(service.Active).Development!;
        Assert.StartsWith(DevRoot, development.DataFolder, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(service.Catalog.DataFolder(id), development.DataFolder);

        Directory.CreateDirectory(development.DataFolder);
        await File.WriteAllTextAsync(Path.Combine(development.DataFolder, "keep.txt"), "x", TestContext.Current.CancellationToken);
        PluginDevelopment.CleanUp(DevRoot);
        Assert.True(File.Exists(Path.Combine(development.DataFolder, "keep.txt")));
    });

    [Fact]
    public async Task Copies_of_ended_runs_go_and_a_running_process_keeps_its_own()
    {
        var runs = Path.Combine(DevRoot, "runs");
        var ended = Path.Combine(runs, "999999-1-abc");
        var unreadable = Path.Combine(runs, "not-a-run-name-at-all");
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var live = Path.Combine(runs, $"{self.Id}-{self.StartTime.ToUniversalTime().Ticks}-abc");
        foreach (var run in new[] { ended, unreadable, live })
        {
            Directory.CreateDirectory(run);
            await File.WriteAllTextAsync(Path.Combine(run, "file.dll"), "x", TestContext.Current.CancellationToken);
        }

        await PluginService.StartAsync(_kit.Root, safeMode: false, PluginHostBridge.Instance, ct: TestContext.Current.CancellationToken); // no flag: a run after the last development run still tidies up

        Assert.False(Directory.Exists(ended));
        Assert.False(Directory.Exists(unreadable));
        Assert.True(Directory.Exists(live));
    }

    /// <summary>The same rules as an install, reported where the author is looking, and nothing of it runs.</summary>
    [Fact]
    public Task A_bad_build_gets_the_reasons_an_install_would_give() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var badManifest = BuildFolder(id);
        await File.WriteAllTextAsync(Path.Combine(badManifest, "plugin.json"), PluginTestKit.Manifest(id: "NotAnId"), TestContext.Current.CancellationToken);
        var otherContract = BuildFolder(PluginShellKit.NewId());
        await File.WriteAllTextAsync(Path.Combine(otherContract, "plugin.json"), PluginTestKit.Manifest(id: PluginShellKit.NewId(), apiVersion: "99.0"), TestContext.Current.CancellationToken);
        var missing = Path.Combine(_kit.Folder, "no-such-folder");

        var service = await StartAsync(false, badManifest, otherContract, missing, "");

        Assert.Empty(service.Active);
        Assert.Equal(4, service.Startup.Entries.Count);
        Assert.All(service.Startup.Entries, e => Assert.Equal(PluginState.Invalid, e.State));
        Assert.Contains(service.Startup.Entries, e => e.Errors.Any(m => m.StartsWith("id:", StringComparison.Ordinal)));
        Assert.Contains(service.Startup.Entries, e => e.Errors.Any(m => m.StartsWith("apiVersion:", StringComparison.Ordinal)));
        Assert.Contains(service.Startup.Entries, e => e.Errors.Any(m => m.Contains("does not exist", StringComparison.Ordinal)));
        Assert.Contains(service.Startup.Entries, e => e.Errors.Any(m => m.Contains("needs a folder", StringComparison.Ordinal)));
        foreach (var entry in service.Startup.Entries) Assert.False((await service.Runtime.ActivateAsync(entry.Id, TestContext.Current.CancellationToken)).Succeeded);

        service.ReportStartup();
        await PluginShellKit.Settle();
        Assert.Contains(_kit.Notices, n => n.Title == "Development plugin not loaded");
    });

    [Fact]
    public Task The_same_id_twice_keeps_the_first_and_the_same_folder_twice_is_one() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var first = BuildFolder(id);
        var service = await StartAsync(false, first, first, BuildFolder(id, version: "2.0.0"));

        Assert.Equal("1.0.0", Assert.Single(service.Active).Version);
        Assert.Equal(2, service.Startup.Entries.Count);
        Assert.Contains(service.Startup.Entries, e => e.State == PluginState.Invalid && e.Errors.Single().Contains("already loaded", StringComparison.Ordinal));
    });

    [Fact]
    public void The_flag_is_repeatable_and_its_folder_is_not_taken_for_a_workspace()
    {
        string[] args = ["--perf", PluginService.DevelopmentFlag, "D:/a", "D:/ws", "--PLUGIN-DEV", "D:/b", "--no-plugins"];
        Assert.Equal(["D:/a", "D:/b"], PluginService.DevelopmentFolders(args));
        Assert.Equal(["D:/ws"], PluginService.PositionalArguments(args));
        Assert.Equal([""], PluginService.DevelopmentFolders([PluginService.DevelopmentFlag]));
        Assert.Null(PluginService.DevelopmentFolders(["--perf", "D:/ws"]));
    }

    [Fact]
    public void A_restart_keeps_the_flag_and_its_folders()
    {
        string[] args = [PluginService.DevelopmentFlag, "D:/a", "--perf", PluginService.DevelopmentFlag, "D:/b", "--restarted-from=7"];
        Assert.Equal([PluginService.DevelopmentFlag, "D:/a", "--perf", PluginService.DevelopmentFlag, "D:/b", "--restarted-from=42"], Program.RestartArguments(args, 42));
    }

    [Fact]
    public Task The_window_says_so_labels_the_row_and_offers_nothing_to_change() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var installedId = PluginShellKit.NewId();
        await new PluginCatalog(_kit.Root).InstallAsync(_kit.Package(id), TestContext.Current.CancellationToken);
        await new PluginCatalog(_kit.Root).InstallAsync(_kit.Package(installedId), TestContext.Current.CancellationToken);
        await StartAsync(false, BuildFolder(id, version: "2.0.0"));

        var extensions = new ExtensionsViewModel();
        await extensions.RefreshAsync();

        Assert.Contains("--plugin-dev", extensions.DevelopmentBanner, StringComparison.Ordinal);
        Assert.Equal(2, extensions.Plugins.Count);
        var row = Assert.Single(extensions.Plugins, p => p.Id == id);
        Assert.True(row.IsDevelopment);
        Assert.Equal("2.0.0", row.Version);
        Assert.False(row.CanEnable || row.CanDisable || row.CanUninstall || row.CanCancelUninstall);
        Assert.False(row.RestartRequired);
        Assert.Contains("1.0.0", row.DevelopmentNote, StringComparison.Ordinal);
        Assert.Contains("development", row.ToString(), StringComparison.Ordinal);
        Assert.True(Assert.Single(extensions.Plugins, p => p.Id == installedId).CanDisable);
        Assert.False(Assert.Single(extensions.Plugins, p => p.Id == installedId).IsDevelopment);

        var window = new ExtensionsWindow { DataContext = extensions };
        window.Show();
        extensions.Selected = row;
        await PluginShellKit.Settle();
        var texts = PluginShellKit.Texts(window).ToList();
        Assert.Contains("Development", window.GetVisualDescendants().OfType<ContentControl>().Where(c => c.IsEffectivelyVisible).Select(c => c.Content as string));
        Assert.Contains(window.GetVisualDescendants().OfType<FluentAvalonia.UI.Controls.FAInfoBar>(), b => b.IsEffectivelyVisible && b.Title == "Development mode");
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content is "Uninstall" or "Disable" or "Enable");
        Assert.Contains(texts, t => t.Contains("Development build from", StringComparison.Ordinal));
        window.Close();
    });

    [Fact]
    public Task With_no_flag_the_window_says_nothing_about_it() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var extensions = new ExtensionsViewModel();
        await extensions.RefreshAsync();
        Assert.Null(extensions.DevelopmentBanner);
        Assert.False(Assert.Single(extensions.Plugins).IsDevelopment);
    });

    /// <summary>What the template generates, through this flag, with its compiled XAML in a real view. Needs the build the explicit PluginTemplateTests leaves under artifacts/.</summary>
    [Fact(Explicit = true)]
    public Task The_template_plugin_runs_from_its_build_folder() => Sta.Run(async () =>
    {
        var build = Path.Combine(DevPaths.Artifacts!, "plugin-template-check", "work", "Example.Hello", "bin", "Debug", "net10.0");
        Assert.SkipUnless(Directory.Exists(build), "Run the explicit PluginTemplateTests first.");
        var service = await StartAsync(false, build);
        Assert.Equal("Hello", Assert.Single(service.Active).Manifest!.Name);
        Assert.Empty(service.Active.Single().Errors);

        var activation = await service.Runtime.ActivateAsync("com.example.hello", TestContext.Current.CancellationToken);
        Assert.True(activation.Succeeded, activation.Fault);
        Assert.Empty(activation.Errors);
        var window = new Window { Content = Assert.IsAssignableFrom<Control>(activation.Panes["pane"]()) };
        window.Show();
        await PluginShellKit.Settle();
        Assert.Contains("Your pane goes here.", PluginShellKit.Texts(window));
        window.Close();
    });

    /// <summary>The host's list of its own assemblies, which the plugin tool can't ask the app for, against what the app really ships.</summary>
    [Fact]
    public void The_list_of_host_assemblies_is_complete()
    {
        var deps = Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location)!, "PostFree.deps.json");
        Assert.SkipUnless(File.Exists(deps), "The app's deps file isn't beside the tests.");
        using var document = JsonDocument.Parse(File.ReadAllText(deps));
        var target = document.RootElement.GetProperty("targets").EnumerateObject().First().Value;
        var shipped = target.EnumerateObject()
            .SelectMany(library => library.Value.TryGetProperty("runtime", out var runtime) ? runtime.EnumerateObject().Select(file => Path.GetFileNameWithoutExtension(file.Name)) : [])
            .Distinct().ToList();

        using var stream = typeof(PluginAudit).Assembly.GetManifestResourceStream("PostFree.Core.Plugins.host-assemblies.txt")!;
        using var reader = new StreamReader(stream);
        var listed = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        var missing = shipped.Where(name => !listed.Contains(name)).ToList();
        Assert.True(missing.Count == 0, $"Add to src/PostFree.Core/Plugins/host-assemblies.txt: {string.Join(", ", missing)}");
    }
}
