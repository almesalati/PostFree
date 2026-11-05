using PostFree.Core.Plugins;

namespace PostFree.Core.Tests;

[Collection(PluginTestCollection.Name)]
public sealed class PluginCatalogTests : IDisposable
{
    const string Id = "com.example.test";
    readonly PluginTestFolder _folder = new();
    readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    string VersionFolder(string version = "1.0.0", string id = Id) => Path.Combine(_folder.Root, id, version);

    string StatePath => Path.Combine(_folder.Root, "state.json");

    PluginCatalog Catalog() => new(_folder.Root);

    async Task Install(PluginCatalog catalog, string version = "1.0.0", string id = Id)
    {
        var result = await catalog.InstallAsync(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(id: id, version: version)), _ct);
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    async Task<PluginEntry> Single(PluginCatalog catalog) => Assert.Single(await catalog.ScanAsync(_ct));

    /// <summary>Puts a plugin on disk without an install, the way a lost state file or a stray copy would leave it.</summary>
    void Place(string manifest, string id = Id, string version = "1.0.0", bool withEntry = true)
    {
        Directory.CreateDirectory(VersionFolder(version, id));
        File.WriteAllText(Path.Combine(VersionFolder(version, id), "plugin.json"), manifest);
        if (withEntry) File.WriteAllText(Path.Combine(VersionFolder(version, id), "PostFree.Plugins.TestPlugin.dll"), "stub");
    }

    void WriteState(string json)
    {
        Directory.CreateDirectory(_folder.Root);
        File.WriteAllText(StatePath, json);
    }

    [Fact]
    public async Task With_no_plugins_folder_nothing_is_created_or_reported()
    {
        var catalog = Catalog();
        var report = await catalog.StartupAsync(ct: _ct);

        Assert.Empty(report.Entries);
        Assert.Empty(await catalog.ScanAsync(_ct));
        Assert.False(Directory.Exists(_folder.Root));
    }

    [Fact]
    public async Task An_install_is_pending_until_the_next_start_and_then_enabled()
    {
        var catalog = Catalog();
        await Install(catalog);

        var pending = await Single(catalog);
        Assert.Equal(PluginState.PendingInstall, pending.State);
        Assert.Equal("1.0.0", pending.PendingVersion);
        Assert.Equal(Id, pending.Manifest!.Id);

        var entry = Assert.Single((await catalog.StartupAsync(ct: _ct)).Entries);
        Assert.Equal(PluginState.Enabled, entry.State);
        Assert.Equal("1.0.0", entry.Version);
        Assert.Null(entry.PendingVersion);
        Assert.Equal(VersionFolder(), entry.Directory);
    }

    [Fact]
    public async Task Disabling_and_enabling_persist_in_the_state_file()
    {
        var catalog = Catalog();
        await Install(catalog);
        await catalog.StartupAsync(ct: _ct);

        await catalog.SetEnabledAsync(Id, false, _ct);
        Assert.Equal(PluginState.Disabled, (await Single(Catalog())).State);
        Assert.Equal(PluginState.Disabled, Assert.Single((await Catalog().StartupAsync(ct: _ct)).Entries).State);

        await catalog.SetEnabledAsync(Id, true, _ct);
        Assert.Equal(PluginState.Enabled, (await Single(Catalog())).State);
    }

    [Fact]
    public async Task State_writes_leave_no_temp_files_and_use_lf()
    {
        var catalog = Catalog();
        await Install(catalog);
        await catalog.SetEnabledAsync(Id, false, _ct);

        Assert.Equal(["state.json"], Directory.EnumerateFiles(_folder.Root).Select(f => Path.GetFileName(f)));
        Assert.DoesNotContain('\r', File.ReadAllText(StatePath));
    }

    [Fact]
    public async Task Uninstall_waits_for_the_next_start_and_keeps_the_data_folder()
    {
        var catalog = Catalog();
        await Install(catalog);
        await catalog.StartupAsync(ct: _ct);
        Directory.CreateDirectory(catalog.DataFolder(Id));

        await catalog.UninstallAsync(Id, _ct);

        Assert.True(File.Exists(Path.Combine(VersionFolder(), "plugin.json")));
        Assert.Equal(PluginState.PendingUninstall, (await Single(catalog)).State);

        var report = await Catalog().StartupAsync(ct: _ct);

        Assert.Empty(report.Entries);
        Assert.Empty(report.Problems);
        Assert.False(Directory.Exists(Path.Combine(_folder.Root, Id)));
        Assert.True(Directory.Exists(catalog.DataFolder(Id)));
        Assert.DoesNotContain(Id, File.ReadAllText(StatePath));
    }

    [Fact]
    public async Task A_pending_uninstall_can_be_taken_back()
    {
        var catalog = Catalog();
        await Install(catalog);
        await catalog.StartupAsync(ct: _ct);

        await catalog.UninstallAsync(Id, _ct);
        await catalog.CancelUninstallAsync(Id, _ct);

        Assert.Equal(PluginState.Enabled, Assert.Single((await Catalog().StartupAsync(ct: _ct)).Entries).State);
    }

    [Fact]
    public async Task Installing_during_a_pending_uninstall_is_refused()
    {
        var catalog = Catalog();
        await Install(catalog);
        await catalog.StartupAsync(ct: _ct);
        await catalog.UninstallAsync(Id, _ct);

        var result = await catalog.InstallAsync(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(version: "2.0.0")), _ct);

        Assert.Equal("id", Assert.Single(result.Errors).Field);
    }

    /// <summary>What deferring is for: a loaded DLL cannot move on Windows. The plugin stays whole and the uninstall is retried at the next start.</summary>
    [Fact]
    public async Task An_uninstall_blocked_by_a_locked_file_stays_pending()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to rename a folder with an open file.");
        var catalog = Catalog();
        await Install(catalog);
        await catalog.StartupAsync(ct: _ct);
        await catalog.UninstallAsync(Id, _ct);

        using (new FileStream(Path.Combine(VersionFolder(), "PostFree.Plugins.TestPlugin.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var blocked = await Catalog().StartupAsync(ct: _ct);
            Assert.Contains(blocked.Problems, p => p.Contains(Id, StringComparison.Ordinal));
            Assert.Equal(PluginState.PendingUninstall, Assert.Single(blocked.Entries).State);
            Assert.True(File.Exists(Path.Combine(VersionFolder(), "plugin.json")));
        }

        Assert.Empty((await Catalog().StartupAsync(ct: _ct)).Entries);
    }

    [Fact]
    public async Task An_update_takes_over_at_the_next_start_keeping_the_enabled_state()
    {
        var catalog = Catalog();
        await Install(catalog);
        await catalog.StartupAsync(ct: _ct);
        await catalog.SetEnabledAsync(Id, false, _ct);

        await Install(catalog, "2.0.0");

        var pending = await Single(catalog);
        Assert.Equal(PluginState.PendingInstall, pending.State);
        Assert.Equal("1.0.0", pending.Version);
        Assert.Equal("2.0.0", pending.PendingVersion);
        Assert.True(File.Exists(Path.Combine(VersionFolder("1.0.0"), "plugin.json")));

        var entry = Assert.Single((await Catalog().StartupAsync(ct: _ct)).Entries);
        Assert.Equal(PluginState.Disabled, entry.State);
        Assert.Equal("2.0.0", entry.Version);
        Assert.False(Directory.Exists(VersionFolder("1.0.0")));
        Assert.True(Directory.Exists(VersionFolder("2.0.0")));
    }

    [Fact]
    public async Task A_second_update_before_restarting_replaces_the_first()
    {
        var catalog = Catalog();
        await Install(catalog);
        await catalog.StartupAsync(ct: _ct);
        await Install(catalog, "2.0.0");
        await Install(catalog, "3.0.0");

        var entry = Assert.Single((await Catalog().StartupAsync(ct: _ct)).Entries);

        Assert.Equal("3.0.0", entry.Version);
        Assert.Equal(["3.0.0"], Directory.EnumerateDirectories(Path.Combine(_folder.Root, Id)).Select(d => Path.GetFileName(d)));
    }

    /// <summary>The app did not put it there, or the state file is gone: either way nobody agreed to run it.</summary>
    [Fact]
    public async Task A_plugin_with_no_state_record_is_disabled_at_its_highest_version()
    {
        Place(PluginTestKit.Manifest(version: "1.9.0"), version: "1.9.0");
        Place(PluginTestKit.Manifest(version: "1.10.0"), version: "1.10.0");

        var entry = await Single(Catalog());

        Assert.Equal(PluginState.Disabled, entry.State);
        Assert.Equal("1.10.0", entry.Version);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "plugins": null }""")]
    [InlineData("[]")]
    public async Task A_corrupt_state_file_means_disabled_not_a_crash(string state)
    {
        Place(PluginTestKit.Manifest());
        WriteState(state);

        Assert.Equal(PluginState.Disabled, Assert.Single((await Catalog().StartupAsync(ct: _ct)).Entries).State);
    }

    [Fact]
    public async Task A_contract_from_another_major_is_incompatible()
    {
        Place(PluginTestKit.Manifest(apiVersion: "99.0"));
        WriteState($$"""{ "plugins": { "{{Id}}": { "enabled": true, "activeVersion": "1.0.0" } } }""");

        Assert.Equal(PluginState.Incompatible, (await Single(Catalog())).State);
    }

    [Theory]
    [InlineData("not json", "plugin.json")]
    [InlineData("{}", "id")]
    public async Task A_bad_manifest_is_invalid_with_the_reason(string manifest, string reason)
    {
        Place(manifest);
        WriteState($$"""{ "plugins": { "{{Id}}": { "enabled": true, "activeVersion": "1.0.0" } } }""");

        var entry = await Single(Catalog());

        Assert.Equal(PluginState.Invalid, entry.State);
        Assert.Contains(entry.Errors, e => e.StartsWith(reason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_manifest_must_agree_with_its_folder_and_have_its_entry_assembly()
    {
        Place(PluginTestKit.Manifest(id: "com.example.other", version: "9.9.9"), withEntry: false);
        WriteState($$"""{ "plugins": { "{{Id}}": { "enabled": true, "activeVersion": "1.0.0" } } }""");

        var entry = await Single(Catalog());

        Assert.Equal(PluginState.Invalid, entry.State);
        Assert.Equal(3, entry.Errors.Count);
    }

    [Fact]
    public async Task A_folder_with_a_bad_name_is_invalid_and_never_read()
    {
        Directory.CreateDirectory(Path.Combine(_folder.Root, "Not A Plugin", "1.0.0"));

        var entry = await Single(Catalog());

        Assert.Equal(PluginState.Invalid, entry.State);
        Assert.Null(entry.Manifest);
    }

    /// <summary>A link could point into a workspace, the one place plugins must never load from.</summary>
    [Fact]
    public async Task A_linked_plugin_folder_is_invalid()
    {
        var elsewhere = Path.Combine(_folder.Path, "workspace", "1.0.0");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "plugin.json"), PluginTestKit.Manifest());
        File.WriteAllText(Path.Combine(elsewhere, "PostFree.Plugins.TestPlugin.dll"), "stub");
        Directory.CreateDirectory(_folder.Root);
        try { Directory.CreateSymbolicLink(Path.Combine(_folder.Root, Id), Path.GetDirectoryName(elsewhere)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Assert.Skip("This machine does not allow creating links: " + ex.Message); }
        WriteState($$"""{ "plugins": { "{{Id}}": { "enabled": true, "activeVersion": "1.0.0" } } }""");

        var entry = await Single(Catalog());

        Assert.Equal(PluginState.Invalid, entry.State);
        Assert.Null(entry.Manifest);
    }

    /// <summary>The state file decides what gets deleted, so its names are not trusted.</summary>
    [Fact]
    public async Task A_tampered_state_file_cannot_delete_outside_the_root()
    {
        var victim = Path.Combine(_folder.Path, "victim");
        Directory.CreateDirectory(victim);
        var escaped = @"..\\victim";
        WriteState($$"""{ "plugins": { "{{escaped}}": { "pendingUninstall": true }, "../victim": { "pendingUninstall": true } } }""");

        await Catalog().StartupAsync(ct: _ct);

        Assert.True(Directory.Exists(victim));
    }

    [Fact]
    public async Task A_tampered_version_cannot_point_outside_the_plugin()
    {
        Directory.CreateDirectory(Path.Combine(_folder.Root, Id));
        WriteState($$"""{ "plugins": { "{{Id}}": { "enabled": true, "activeVersion": "../../.." } } }""");

        Assert.NotEqual(PluginState.Enabled, (await Single(Catalog())).State);
    }

    [Fact]
    public async Task Reserved_folders_are_not_plugins_and_staging_is_emptied_at_startup()
    {
        var catalog = Catalog();
        await Install(catalog);
        Directory.CreateDirectory(Path.Combine(_folder.Root, ".staging", "leftover"));
        Directory.CreateDirectory(catalog.DataFolder(Id));

        var report = await catalog.StartupAsync(ct: _ct);

        Assert.Equal(Id, Assert.Single(report.Entries).Id);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_folder.Root, ".staging")));
    }

    string DeadMarkerState(string version = "1.0.0") =>
        $$"""{ "plugins": { "{{Id}}": { "enabled": true, "activeVersion": "{{version}}", "activatingPid": 2147483000, "activatingProcessStartTicks": 1 } } }""";

    [Fact]
    public async Task A_marker_from_a_run_that_ended_disables_the_plugin_and_reports_it()
    {
        Place(PluginTestKit.Manifest());
        WriteState(DeadMarkerState());

        var report = await Catalog().StartupAsync(ct: _ct);

        Assert.Equal([Id], report.CrashedPlugins);
        var entry = Assert.Single(report.Entries);
        Assert.Equal(PluginState.Faulted, entry.State);
        Assert.Contains("activating", entry.Fault, StringComparison.Ordinal);

        // Reported once, but remembered.
        var next = await Catalog().StartupAsync(ct: _ct);
        Assert.Empty(next.CrashedPlugins);
        Assert.Equal(PluginState.Faulted, Assert.Single(next.Entries).State);
    }

    [Fact]
    public async Task Enabling_a_crashed_plugin_clears_the_fault()
    {
        Place(PluginTestKit.Manifest());
        WriteState(DeadMarkerState());
        var catalog = Catalog();
        await catalog.StartupAsync(ct: _ct);

        await catalog.SetEnabledAsync(Id, true, _ct);

        var entry = Assert.Single((await Catalog().StartupAsync(ct: _ct)).Entries);
        Assert.Equal(PluginState.Enabled, entry.State);
        Assert.Null(entry.Fault);
    }

    [Fact]
    public async Task An_update_clears_a_crash_fault_but_leaves_the_plugin_disabled()
    {
        Place(PluginTestKit.Manifest());
        WriteState(DeadMarkerState());
        var catalog = Catalog();
        await catalog.StartupAsync(ct: _ct);
        await Install(catalog, "2.0.0");

        var entry = Assert.Single((await Catalog().StartupAsync(ct: _ct)).Entries);

        Assert.Equal("2.0.0", entry.Version);
        Assert.Equal(PluginState.Disabled, entry.State);
    }

    /// <summary>Several instances of the app can run at once.</summary>
    [Fact]
    public async Task A_marker_from_a_process_still_running_is_not_a_crash()
    {
        var running = Catalog();
        await Install(running);
        await running.StartupAsync(ct: _ct);
        running.MarkActivating(Id);

        var report = await Catalog().StartupAsync(ct: _ct);

        Assert.Empty(report.CrashedPlugins);
        Assert.Equal(PluginState.Enabled, Assert.Single(report.Entries).State);
    }

    [Fact]
    public async Task A_reused_process_id_with_another_start_time_is_still_a_crash()
    {
        Place(PluginTestKit.Manifest());
        WriteState($$"""{ "plugins": { "{{Id}}": { "enabled": true, "activeVersion": "1.0.0", "activatingPid": {{Environment.ProcessId}}, "activatingProcessStartTicks": 1 } } }""");

        Assert.Equal([Id], (await Catalog().StartupAsync(ct: _ct)).CrashedPlugins);
    }

    [Fact]
    public async Task Safe_mode_still_lists_plugins_and_applies_pending_work()
    {
        var catalog = Catalog();
        await Install(catalog);
        await Install(catalog, version: "1.0.0", id: "com.example.other");
        await catalog.StartupAsync(ct: _ct);
        await catalog.UninstallAsync("com.example.other", _ct);

        var report = await Catalog().StartupAsync(safeMode: true, _ct);

        Assert.True(report.SafeMode);
        Assert.Equal(Id, Assert.Single(report.Entries).Id);
    }

    [Fact]
    public async Task A_bad_plugin_id_is_refused_when_changing_state()
    {
        var catalog = Catalog();
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.UninstallAsync("../evil", _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SetEnabledAsync("../evil", false, _ct));
    }
}
