using System.Reflection;
using System.Runtime.Loader;
using PostFree.Core.Plugins;
using PostFree.Plugins;

namespace PostFree.Core.Tests;

/// <summary>Everything here loads the real test plugin through a real load context. Load contexts are not collectible,
/// so each test uses its own id and folder, and the DLLs stay until the test process ends.</summary>
[Collection(PluginTestCollection.Name)]
public sealed class PluginRuntimeTests : IDisposable
{
    readonly PluginTestFolder _folder = new();
    readonly RecordingBridge _bridge = new();
    readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    readonly string _id = "com.example.t" + Guid.NewGuid().ToString("N");

    public void Dispose() => _folder.Dispose();

    PluginCatalog Catalog() => new(_folder.Root);

    /// <summary>Installs the manifest as a package and starts up, so the plugin is enabled.</summary>
    async Task<(PluginRuntime Runtime, PluginCatalog Catalog, PluginStartupReport Report)> Start(string entryType, string contributions = "{}", TimeSpan? budget = null, Func<string, bool>? includeFile = null, Action<string>? changeInstalled = null, string permissions = "[]")
    {
        var catalog = Catalog();
        var package = PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: _id, entryType: entryType, contributions: contributions, permissions: permissions), includeFile);
        var result = await catalog.InstallAsync(package, _ct);
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        changeInstalled?.Invoke(Path.Combine(_folder.Root, _id, "1.0.0"));
        var report = await catalog.StartupAsync(ct: _ct);
        return (new PluginRuntime(catalog, report, _bridge, budget), catalog, report);
    }

    static Assembly LoadedPlugin(string id) =>
        AssemblyLoadContext.All.Single(c => c.Name == "plugin:" + id).Assemblies.Single(a => a.GetName().Name == "PostFree.Plugins.TestPlugin");

    static object? Diagnostic(string id, string member, Assembly? assembly = null)
    {
        var type = (assembly ?? LoadedPlugin(id)).GetType(PluginTestKit.TestPluginNamespace + ".Diagnostics")!;
        return type.GetProperty(member)?.GetValue(null) ?? type.GetMethod(member)!.Invoke(null, null);
    }

    /// <summary>The state file is being replaced while this polls, and Windows can refuse a read at that moment.</summary>
    bool MarkerPresent()
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return File.ReadAllText(Path.Combine(_folder.Root, "state.json")).Contains("activatingPid", StringComparison.Ordinal); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 50) { Thread.Sleep(5); }
        }
    }

    PluginEntry Entry(PluginRuntime runtime) => runtime.Plugins.Single(p => p.Id == _id);

    [Theory]
    [InlineData("[]", false)]
    [InlineData("""["variables"]""", false)]
    [InlineData("""["requests"]""", true)]
    public async Task The_workspace_answers_only_with_the_declared_permission(string permissions, bool allowed)
    {
        var (runtime, _, _) = await Start("FullPlugin", PluginTestKit.AllContributions, permissions: permissions);
        var activation = await runtime.ActivateAsync(_id, _ct);
        using var arguments = System.Text.Json.JsonDocument.Parse("""{"a":1}""");

        var call = await runtime.InvokeAsync(_id, "tool", Timeout.InfiniteTimeSpan, ct => activation.McpTools["tool"](arguments.RootElement, ct), _ct);

        Assert.Equal(allowed, call.Succeeded);
        if (allowed) Assert.Equal("""{"a":1} 0""", call.Value);
        else Assert.Contains("\"requests\"", call.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_real_plugin_activates_and_serves_every_contribution_kind()
    {
        var (runtime, _, _) = await Start("FullPlugin", PluginTestKit.AllContributions);

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.True(activation.Succeeded, activation.Fault);
        Assert.Empty(activation.Errors);
        Assert.Equal(6, activation.Commands.Count);
        Assert.NotNull(activation.Panes["pane"]());
        Assert.Equal("x", ((PluginDocumentRequest)activation.Documents["doc"](new() { Argument = "x" })).Argument);
        Assert.NotNull(activation.OptionsPages["options"]());
        await activation.HostActions["host-action"](new() { Id = Guid.NewGuid(), Name = "h", Address = "a" }, _ct);

        var hooked = await activation.RequestHooks["hook"].BeforeSendAsync(new() { Method = "GET", Url = "http://x" }, _ct);
        Assert.Equal(new PluginHeader("X-Test-Plugin", "1"), Assert.Single(hooked!.Headers));

        var file = Path.Combine(_folder.Path, "a.lines");
        await File.WriteAllLinesAsync(file, ["http://one", "http://two"], _ct);
        var imported = await activation.Importers["importer"].ImportAsync(new() { FilePath = file }, _ct);
        Assert.Equal(2, Assert.Single(imported.Collections).Requests.Count);

        Assert.Contains(_bridge.Logs, l => l.Contains("activating", StringComparison.Ordinal));
        Assert.True(Directory.Exists(new PluginCatalog(_folder.Root).DataFolder(_id)));
    }

    [Fact]
    public async Task The_plugin_sees_the_hosts_contract_and_framework_and_its_own_private_dependencies()
    {
        var (runtime, _, _) = await Start("FullPlugin", PluginTestKit.AllContributions);
        Assert.True((await runtime.ActivateAsync(_id, _ct)).Succeeded);
        var installed = Path.Combine(_folder.Root, _id, "1.0.0");

        Assert.Same(typeof(IPlugin), Diagnostic(_id, "ContractType"));
        Assert.Equal("Default", Diagnostic(_id, "ContractContext"));
        Assert.Equal("Default", Diagnostic(_id, "FrameworkContext"));
        Assert.Equal("plugin:" + _id, Diagnostic(_id, "OwnContext"));

        var addon = ((string)Diagnostic(_id, "AddonLocation")!).Split('|');
        Assert.Equal("plugin:" + _id, addon[0]);
        Assert.StartsWith(installed, addon[1], StringComparison.OrdinalIgnoreCase);

        var sqlite = ((string)Diagnostic(_id, "SqliteManagedLocation")!).Split('|');
        Assert.Equal("plugin:" + _id, sqlite[0]);
        Assert.StartsWith(installed, sqlite[1], StringComparison.OrdinalIgnoreCase);

        var native = ((string)Diagnostic(_id, "SqliteNativeLocation")!).Split('|');
        Assert.NotEmpty(native[0]);
        Assert.Contains(native.Skip(1), path => path.StartsWith(installed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>With no deps file every DLL in the folder is offered: the shipped copies of the contract and of the framework must still lose.</summary>
    [Fact]
    public async Task Copies_of_the_contract_and_framework_in_the_plugins_folder_are_ignored()
    {
        var (runtime, _, _) = await Start("FullPlugin", PluginTestKit.AllContributions, includeFile: name => !name.EndsWith(".deps.json", StringComparison.Ordinal), changeInstalled: installed =>
        {
            File.Copy(typeof(IPlugin).Assembly.Location, Path.Combine(installed, "PostFree.Plugins.Abstractions.dll"));
            File.Copy(typeof(System.Text.Json.JsonDocument).Assembly.Location, Path.Combine(installed, "System.Text.Json.dll"));
        });

        Assert.True((await runtime.ActivateAsync(_id, _ct)).Succeeded);

        Assert.Same(typeof(IPlugin), Diagnostic(_id, "ContractType"));
        Assert.Equal("Default", Diagnostic(_id, "ContractContext"));
        Assert.Equal("Default", Diagnostic(_id, "FrameworkContext"));
    }

    [Theory]
    [InlineData("PostFree.Plugins.Abstractions", true)]
    [InlineData("Avalonia", true)]
    [InlineData("Avalonia.Base", true)]
    [InlineData("AvaloniaEdit", true)]
    [InlineData("FluentAvalonia", true)]
    [InlineData("FluentIcons.Avalonia", true)]
    [InlineData("CommunityToolkit.Mvvm", true)]
    [InlineData("SkiaSharp", true)]
    [InlineData("Microsoft.Data.Sqlite", false)]
    [InlineData("YamlDotNet", false)]
    [InlineData("CommunityToolkit.HighPerformance", false)]
    public void Shared_names_are_the_ones_crossing_the_boundary(string name, bool shared) => Assert.Equal(shared, PluginLoadContext.IsHostShared(name));

    /// <summary>A contract the host cannot satisfy must fail, even with a copy in the plugin's folder to offer: a parallel contract cannot work.</summary>
    [Fact]
    public async Task A_shared_assembly_newer_than_the_hosts_fails_to_load()
    {
        var (_, catalog, _) = await Start("FullPlugin", includeFile: name => !name.EndsWith(".deps.json", StringComparison.Ordinal), changeInstalled: installed =>
            File.Copy(typeof(IPlugin).Assembly.Location, Path.Combine(installed, "PostFree.Plugins.Abstractions.dll")));
        var context = new PluginLoadContext(_id + ".direct", Path.Combine(catalog.Root, _id, "1.0.0", "PostFree.Plugins.TestPlugin.dll"));

        Assert.ThrowsAny<IOException>(() => context.LoadFromAssemblyName(new AssemblyName("PostFree.Plugins.Abstractions") { Version = new(99, 0, 0, 0) }));

        Assert.DoesNotContain(context.Assemblies, a => a.GetName().Name == "PostFree.Plugins.Abstractions");
        Assert.Same(typeof(IPlugin).Assembly, context.LoadFromAssemblyName(new AssemblyName("PostFree.Plugins.Abstractions")));
    }

    [Fact]
    public async Task Nothing_loads_until_something_asks_and_activation_happens_once()
    {
        var (runtime, _, _) = await Start("FullPlugin", PluginTestKit.AllContributions);

        Assert.DoesNotContain(AssemblyLoadContext.All, c => c.Name == "plugin:" + _id);
        Assert.False(MarkerPresent());

        var all = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => runtime.ActivateAsync(_id, _ct)));

        Assert.All(all, a => Assert.Same(all[0], a));
        Assert.Single(AssemblyLoadContext.All, c => c.Name == "plugin:" + _id);
        Assert.Single(_bridge.Logs, l => l.Contains("activating", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ThrowingPlugin", "activation exploded")]
    [InlineData("ThrowingConstructorPlugin", "constructor exploded")]
    [InlineData("ThrowingStaticConstructorPlugin", "static constructor exploded")]
    [InlineData("NotAPlugin", "does not implement")]
    [InlineData("NoSuchType", "NoSuchType")]
    public async Task A_failing_plugin_becomes_a_fault_and_clears_its_marker(string entryType, string expected)
    {
        var (runtime, catalog, _) = await Start(entryType);

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.False(activation.Succeeded);
        Assert.Contains(expected, activation.Fault, StringComparison.Ordinal);
        Assert.Empty(activation.Commands);
        var entry = Entry(runtime);
        Assert.Equal(PluginState.Faulted, entry.State);
        Assert.Equal(activation.Fault, entry.Fault);
        Assert.False(MarkerPresent());
        Assert.Contains(_bridge.Logs, l => l.Contains("Error", StringComparison.Ordinal) && l.Contains(expected, StringComparison.Ordinal));

        // An exception is not a crash: the next run tries again.
        Assert.Empty((await catalog.StartupAsync(ct: _ct)).CrashedPlugins);
        Assert.Equal(PluginState.Enabled, (await catalog.ScanAsync(_ct)).Single().State);
    }

    [Fact]
    public async Task An_entry_assembly_that_is_not_an_assembly_is_a_fault()
    {
        var (runtime, _, _) = await Start("FullPlugin", changeInstalled: installed =>
            File.WriteAllText(Path.Combine(installed, "PostFree.Plugins.TestPlugin.dll"), "not an assembly"));

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.Contains("BadImageFormat", activation.Fault, StringComparison.Ordinal);
    }

    /// <summary>A dependency is only needed once a method uses it, so the failure stays inside that call. The add-on is one the host does not have either.</summary>
    [Fact]
    public async Task A_missing_private_dependency_fails_the_call_not_the_host()
    {
        var (runtime, _, _) = await Start("FullPlugin", PluginTestKit.AllContributions, includeFile: name => name != "Avalonia.PfTestAddon.dll");
        Assert.True((await runtime.ActivateAsync(_id, _ct)).Succeeded);

        var result = await runtime.InvokeAsync<object?>(_id, "diagnostic", TimeSpan.FromSeconds(30), _ => Task.FromResult(Diagnostic(_id, "AddonLocation")), _ct);

        Assert.Equal(PluginCallStatus.Failed, result.Status);
        Assert.Contains("Avalonia.PfTestAddon", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_plugin_failing_does_not_touch_another()
    {
        var catalog = Catalog();
        var good = _id + ".good";
        var bad = _id + ".bad";
        Assert.True((await catalog.InstallAsync(PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: good, entryType: "FullPlugin", contributions: PluginTestKit.AllContributions)), _ct)).IsValid);
        Assert.True((await catalog.InstallAsync(PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: bad, entryType: "ThrowingPlugin")), _ct)).IsValid);
        var runtime = new PluginRuntime(catalog, await catalog.StartupAsync(ct: _ct), _bridge);

        Assert.False((await runtime.ActivateAsync(bad, _ct)).Succeeded);
        Assert.True((await runtime.ActivateAsync(good, _ct)).Succeeded);
        Assert.Equal(PluginState.Enabled, runtime.Plugins.Single(p => p.Id == good).State);
        Assert.Equal(PluginState.Faulted, runtime.Plugins.Single(p => p.Id == bad).State);
    }

    [Fact]
    public async Task A_plugin_that_overruns_its_budget_is_a_fault()
    {
        var (runtime, _, _) = await Start("HangingPlugin", budget: TimeSpan.FromMilliseconds(200));

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.Contains("did not finish", activation.Fault, StringComparison.Ordinal);
        Assert.False(MarkerPresent());
    }

    /// <summary>A plugin that holds its thread and ignores the token cannot hold the host, and cannot register once it is too late.</summary>
    [Fact]
    public async Task A_plugin_that_blocks_its_thread_does_not_block_the_host()
    {
        var (runtime, _, _) = await Start("BlockingPlugin", PluginTestKit.OneCommand, budget: TimeSpan.FromMilliseconds(200));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(1400), $"Took {watch.Elapsed}");
        Assert.Contains("did not finish", activation.Fault, StringComparison.Ordinal);
        Assert.Empty(activation.Commands);

        var field = LoadedPlugin(_id).GetType(PluginTestKit.TestPluginNamespace + ".BlockingPlugin")!.GetField("LateRegistrationError")!;
        while (watch.Elapsed < TimeSpan.FromSeconds(10) && field.GetValue(null) is null) await Task.Delay(50, _ct);
        Assert.IsType<InvalidOperationException>(field.GetValue(null));
    }

    [Fact]
    public async Task The_marker_is_on_disk_during_activation_and_gone_after()
    {
        var (runtime, _, _) = await Start("BlockingPlugin", budget: TimeSpan.FromSeconds(30));

        var activating = runtime.ActivateAsync(_id, _ct);
        while (!activating.IsCompleted && !MarkerPresent()) await Task.Delay(5, _ct);
        Assert.True(MarkerPresent(), "The marker should be written before plugin code runs.");

        await activating;
        Assert.False(MarkerPresent());
    }

    [Fact]
    public async Task A_clean_exit_during_activation_is_not_reported_as_a_crash()
    {
        var (runtime, _, _) = await Start("BlockingPlugin", budget: TimeSpan.FromSeconds(30));
        var activating = runtime.ActivateAsync(_id, _ct);
        while (!activating.IsCompleted && !MarkerPresent()) await Task.Delay(5, _ct);

        runtime.NotifyShutdown();

        Assert.False(MarkerPresent());
        await activating;
    }

    [Fact]
    public async Task A_contribution_declared_but_not_registered_is_reported_and_the_rest_works()
    {
        const string contributions = """{ "commands": [{ "id": "say", "title": "A" }, { "id": "other", "title": "B" }], "panes": [{ "id": "pane", "title": "P" }] }""";
        var (runtime, _, _) = await Start("PartialPlugin", contributions);

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.True(activation.Succeeded);
        Assert.Equal(["say"], activation.Commands.Keys);
        Assert.Equal(2, activation.Errors.Count);
        Assert.Contains(activation.Errors, e => e.Contains("Command 'other'", StringComparison.Ordinal));
        Assert.Contains(activation.Errors, e => e.Contains("Pane 'pane'", StringComparison.Ordinal));
        Assert.Equal(activation.Errors, Entry(runtime).Errors);
        Assert.Equal(PluginState.Enabled, Entry(runtime).State);
        Assert.Equal(2, _bridge.Logs.Count(l => l.Contains("was not registered", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Registering_what_the_manifest_does_not_declare_is_rejected()
    {
        var (runtime, _, _) = await Start("MisregisteringPlugin", PluginTestKit.OneCommand);

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.True(activation.Succeeded);
        Assert.Equal(["say"], activation.Commands.Keys);
        Assert.Empty(activation.Panes);
        var errors = (System.Collections.IEnumerable)LoadedPlugin(_id).GetType(PluginTestKit.TestPluginNamespace + ".MisregisteringPlugin")!.GetField("Errors")!.GetValue(null)!;
        var messages = errors.Cast<Exception>().ToList();
        Assert.Equal(4, messages.Count);
        Assert.Contains("'not-declared' is not declared", messages[0].Message, StringComparison.Ordinal);
        Assert.Contains("Pane 'say' is not declared", messages[1].Message, StringComparison.Ordinal);
        Assert.Contains("already registered", messages[2].Message, StringComparison.Ordinal);
        Assert.IsType<ArgumentNullException>(messages[3]);
    }

    [Fact]
    public async Task An_undeclared_registration_left_uncaught_faults_the_plugin()
    {
        var (runtime, _, _) = await Start("UndeclaredPlugin", PluginTestKit.OneCommand);

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.Contains("not declared", activation.Fault, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Safe_mode_loads_nothing()
    {
        var catalog = Catalog();
        Assert.True((await catalog.InstallAsync(PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: _id, contributions: PluginTestKit.AllContributions)), _ct)).IsValid);
        var runtime = new PluginRuntime(catalog, await catalog.StartupAsync(safeMode: true, _ct), _bridge);

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.Contains("safe mode", activation.Fault, StringComparison.Ordinal);
        Assert.DoesNotContain(AssemblyLoadContext.All, c => c.Name == "plugin:" + _id);
        Assert.Single(runtime.Plugins);
    }

    [Fact]
    public async Task A_disabled_plugin_does_not_load_even_if_asked()
    {
        var (_, catalog, _) = await Start("FullPlugin", PluginTestKit.AllContributions);
        await catalog.SetEnabledAsync(_id, false, _ct);
        var runtime = new PluginRuntime(catalog, await catalog.StartupAsync(ct: _ct), _bridge);

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.False(activation.Succeeded);
        Assert.DoesNotContain(AssemblyLoadContext.All, c => c.Name == "plugin:" + _id);
    }

    [Fact]
    public async Task Enabling_during_a_run_does_not_change_that_run()
    {
        var (_, catalog, _) = await Start("FullPlugin", PluginTestKit.AllContributions);
        await catalog.SetEnabledAsync(_id, false, _ct);
        var runtime = new PluginRuntime(catalog, await catalog.StartupAsync(ct: _ct), _bridge);

        await catalog.SetEnabledAsync(_id, true, _ct);

        Assert.False((await runtime.ActivateAsync(_id, _ct)).Succeeded);
    }

    [Fact]
    public async Task An_unknown_plugin_is_a_fault_not_an_exception()
    {
        var runtime = new PluginRuntime(Catalog(), new PluginStartupReport(), _bridge);
        Assert.False((await runtime.ActivateAsync("com.example.none", _ct)).Succeeded);
    }

    [Fact]
    public async Task A_caller_giving_up_does_not_stop_the_activation_for_others()
    {
        var (runtime, _, _) = await Start("BlockingPlugin", budget: TimeSpan.FromSeconds(30));
        using var gaveUp = new CancellationTokenSource();
        var first = runtime.ActivateAsync(_id, gaveUp.Token);
        var second = runtime.ActivateAsync(_id, _ct);

        await gaveUp.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True((await second).Succeeded);
    }

    [Fact]
    public async Task Calls_into_a_plugin_report_failure_time_outs_and_cancellation_instead_of_throwing()
    {
        var (runtime, _, _) = await Start("FullPlugin", PluginTestKit.AllContributions);
        var activation = await runtime.ActivateAsync(_id, _ct);
        var budget = TimeSpan.FromMilliseconds(150);

        Assert.True((await runtime.InvokeAsync(_id, "command say", budget * 100, activation.Commands["say"], _ct)).Succeeded);

        var boom = await runtime.InvokeAsync(_id, "command boom", budget * 100, activation.Commands["boom"], _ct);
        Assert.Equal(PluginCallStatus.Failed, boom.Status);
        Assert.Contains("command failed", boom.Error, StringComparison.Ordinal);
        Assert.Contains(_bridge.Logs, l => l.Contains("command boom failed", StringComparison.Ordinal));

        Assert.Equal(PluginCallStatus.TimedOut, (await runtime.InvokeAsync(_id, "command hang", budget, activation.Commands["hang"], _ct)).Status);
        Assert.Equal(PluginCallStatus.TimedOut, (await runtime.InvokeAsync(_id, "command hang", budget, activation.Commands["hang-ignoring-token"], _ct)).Status);

        using var cancel = new CancellationTokenSource(budget);
        var canceled = await runtime.InvokeAsync(_id, "command hang", Timeout.InfiniteTimeSpan, activation.Commands["hang"], cancel.Token);
        Assert.Equal(PluginCallStatus.Canceled, canceled.Status);

        Assert.Equal(7, (await runtime.InvokeAsync(_id, "value", budget * 100, _ => Task.FromResult(7), _ct)).Value);
    }

    [Fact]
    public async Task Host_services_reach_the_bridge_tagged_with_the_plugin_and_only_for_declared_documents()
    {
        var (runtime, _, _) = await Start("FullPlugin", PluginTestKit.AllContributions);
        var activation = await runtime.ActivateAsync(_id, _ct);
        var budget = TimeSpan.FromSeconds(30);

        await activation.Commands["say"](_ct);
        await activation.Commands["open"](_ct);
        var undeclared = await runtime.InvokeAsync(_id, "open", budget, activation.Commands["open-undeclared"], _ct);

        Assert.Equal([$"{_id}: Info: hello"], _bridge.Notices);
        Assert.Equal([$"{_id}: doc: arg"], _bridge.Documents);
        Assert.Contains("'nope' is not declared", undeclared.Error, StringComparison.Ordinal);
    }

    /// <summary>Core and Avalonia can change without breaking plugins only if the contract depends on neither.</summary>
    [Fact]
    public void The_contract_references_only_the_framework() =>
        Assert.All(typeof(IPlugin).Assembly.GetReferencedAssemblies(), a => Assert.StartsWith("System.", a.Name + ".", StringComparison.Ordinal));
}
