# Plugin system: plan and status

In-process .NET plugins, each in its own `AssemblyLoadContext`, Visual Studio style: a declarative manifest and lazy activation. Plugins install from local `.pfplugin` files only. There is no gallery and no network, and unsigned plugins are allowed with a warning. Enable, disable, install and uninstall all take effect after a restart; there is no live load or unload, and load contexts are not collectible.

## Status

| Layer | State |
| --- | --- |
| Contract (`src/PostFree.Plugins.Abstractions`) | Done |
| Manifest, package reader, installer, catalog, crash guard, load context, activation (`src/PostFree.Core/Plugins/`) | Done, with tests |
| Single-file publish | Verified on win-x64 by a real publish; Linux and macOS not yet run |
| Shell: Extensions window, consent dialog, registries, `--no-plugins` flag | Not started |
| Request hooks in the send path, importers in the import flow | Not started |
| User guide | Not started |

## The contract

`PostFree.Plugins.Abstractions` references only the framework. It does not reference Core or Avalonia, and it exposes its own DTOs, so Core can change without breaking plugins. A test pins this.

- `PluginApi.Version` is major.minor. A plugin is compatible when the major matches and its minor is not above the host's. Additive changes bump the minor, breaking changes the major. Keep `<AssemblyVersion>` in the csproj in step; a test pins this too.
- `IPlugin.ActivateAsync(IPluginContext, CancellationToken)` is the entry point.
- `IPluginContext` gives the plugin's identity, a logger, its private data folder, the narrow `IPluginHost` services (show a notice, open a declared document) and one `Register*` method per contribution kind.
- `IRequestHook` and `IImporter` take contract DTOs and a cancellation token, so the host can run them under a time budget.
- View factories return `object`. It must be an Avalonia `Control`, and the host verifies that. Authors reference Avalonia themselves and get the host's copy at run time.

What stays additive:

- Members may be added to `IPluginContext`, `IPluginHost` and `IPluginLogger`, because only the host implements them.
- `IPlugin`, `IRequestHook` and `IImporter` are implemented by plugins, so a new member needs a default implementation.
- DTOs use `init` properties, not positional records, so adding a property is not a binary break.

Secrets, the workspace store and view-models are deliberately not exposed. A hook does see resolved values, secrets included; see the trust model.

## Manifest

`plugin.json` at the root of the package. Unknown properties are ignored. `PluginManifest.Parse` returns per-field errors such as `contributions.commands[2].id`.

```json
{
  "id": "com.example.hello",
  "name": "Hello",
  "version": "1.2.0",
  "publisher": "Example",
  "description": "Says hello.",
  "apiVersion": "1.0",
  "entryAssembly": "Example.Hello.dll",
  "entryType": "Example.Hello.HelloPlugin",
  "contributions": {
    "commands": [{ "id": "say", "title": "Tools/Hello/Say hello", "icon": "Hand", "shortcut": "Ctrl+Alt+H" }],
    "panes": [{ "id": "pane", "title": "Hello", "icon": "Hand" }],
    "documents": [{ "id": "doc", "title": "Hello document" }],
    "optionsPages": [{ "id": "options", "title": "Hello" }],
    "hostActions": [{ "id": "greet", "title": "Greet host" }],
    "requestHooks": [{ "id": "sign", "title": "Sign requests" }],
    "importers": [{ "id": "hello-import", "title": "Hello files", "fileExtensions": [".hello"] }]
  }
}
```

| Field | Rule |
| --- | --- |
| `id` | Reverse-DNS, lower case, at least two parts, at most 128 characters. It names a folder, so path tricks and device names are rejected. |
| `version` | `major.minor.patch` with an optional `-prerelease`. It names a folder. |
| `name`, `publisher` | Required, at most 100 characters. No control or formatting characters, because the consent dialog shows them. |
| `description` | Optional, at most 2,000 characters, same character rule. |
| `apiVersion` | `major.minor`. |
| `entryAssembly` | A `.dll` file name at the package root, with no folder. |
| `entryType` | Full type name; nested types use `+`. |
| contribution `id` | Letters, digits, `.`, `_`, `-`. Unique within its kind. |
| contribution `title` | Required. For a command it is a menu path: `Tools/Hello/Say hello`, where the last segment is the label (`TitlePath` splits it). |
| `icon` | Optional FluentIcons symbol name; the shell decides what to do with an unknown one. |
| `shortcut` | Optional key gesture; the shell parses it. |
| `fileExtensions` | At least one, each starting with a dot. |

## Packages and install

A `.pfplugin` is a zip with `plugin.json` and the entry assembly at its root. Nothing in it is trusted. Every entry is checked before any is written:

- Rejected: `..` segments, absolute and drive paths, UNC paths, alternate data streams, device names, names ending in a dot or space, symlinks (Unix mode bits or the Windows reparse flag), and two entries for one file, including names differing only by case.
- Capped: 5,000 entries, 512 MB uncompressed and 1 MB for the manifest (`PluginPackageLimits`). Bytes are counted again while unpacking, because a zip's declared sizes can lie.

`PluginPackage.InspectAsync` validates without writing anything, for the consent dialog. `PluginCatalog.InstallAsync` validates again from one held-open file, unpacks into `.staging/<guid>`, then renames to the final folder. A failure leaves what is installed untouched. A bad package is reported in `PluginInspection.Errors` and does not throw. Inspection accepts a package for another API major and reports the manifest; install refuses it.

## Location

Plugins install under `<app data root>/plugins/<id>/<version>/`. The app data root is under the git-ignored `artifacts/` folder at the repo root when running from the repo (dev; `artifacts/appdata`), and `ApplicationData/PostFree.Avalonia/` in published builds. The app decides this: `PluginCatalog` takes the root as a required constructor argument, has no default, and never consults OS special folders. Tests pass a temp folder.

```text
<root>/state.json            enabled state, pending operations, crash bookkeeping
<root>/<id>/<version>/       an installed plugin
<root>/.data/<id>/           the plugin's private data, kept across updates and uninstall
<root>/.staging/             temp folders and folders on their way out, emptied at startup
```

**Plugins are never discovered from or loaded out of a workspace.** A workspace is a git repo, so that would run a teammate's code on clone. The catalog has no workspace input, and a plugin or version folder that is a link is reported invalid, so a link cannot point it at one.

## States

`PluginCatalog.ScanAsync` reads manifests only and loads no assembly. `PluginEntry.State` is one of these, checked in this order:

| State | Meaning |
| --- | --- |
| `PendingUninstall` | Goes at the next start. |
| `PendingInstall` | A first install or update that applies at the next start. For an update, `Version` is the running one and `PendingVersion` the new one. |
| `Invalid` | Bad manifest, a manifest that disagrees with its folder, a missing entry assembly, or a link. See `Errors`. |
| `Incompatible` | The API version does not fit this app. |
| `Faulted` | Crashed during activation in an earlier run, or failed activation in this run (`PluginRuntime.Plugins` only). See `Fault`. |
| `Enabled`, `Disabled` | As set by the user. A folder with no state record is `Disabled`: nobody agreed to run it. |

A missing or corrupt state file reads as empty, so plugins show as disabled, the safe way to be wrong. Ids and versions read back from it are re-validated, because the file decides what gets deleted.

Uninstall and update are deferred because DLLs are locked on Windows. A pending operation is recorded and applied by `StartupAsync` before any load. Removal renames the folder into `.staging` first, so a locked plugin stays whole: it stays pending, is reported in `Problems`, and is retried at the next start. An update keeps the enabled state and clears a recorded fault.

## Activation lifecycle

1. **App start.** `PluginCatalog.StartupAsync(safeMode)` applies pending operations, turns crash markers into disabled plugins and scans, all off the UI thread. With no plugins folder it costs one existence check and creates nothing. Nothing in Core starts this: no static constructors and no Core startup path, so the server never loads a plugin.
2. **Shell setup.** The shell builds menus, panes and the rest from `PluginEntry.Manifest.Contributions`. No plugin code has run.
3. **First use.** `PluginRuntime.ActivateAsync(id)` writes the crash marker, then off the UI thread creates the load context, loads the entry assembly, creates the entry type and calls `ActivateAsync` with a time budget (10 s by default). Activation happens once per run; concurrent callers share it.
4. **After activation.** Registration closes and the marker clears. A contribution declared but not registered is reported in `PluginActivation.Errors` and `PluginEntry.Errors`, and the rest of the plugin works. Registering an undeclared id or a duplicate throws `ArgumentException` to the plugin; left uncaught, it fails that activation.
5. **Failure.** An exception, or an overrun of the budget, becomes a fault on that plugin (`PluginActivation.Fault`, `PluginState.Faulted`). It is never thrown into the host, and the next run tries again. A plugin that blocks its thread and ignores the token cannot hold the host, but it cannot be stopped either: its thread runs until it returns or the app exits.

**Crash guard.** The marker is in `state.json`, with the process id and start time. If a start finds a marker and that process is gone, the plugin is disabled with a `Fault` and listed in `CrashedPlugins`. A marker from a live process is another instance activating, not a crash. Calling `SetEnabledAsync(id, true)` retries. Call `NotifyShutdown()` on a clean exit, or closing the app mid-activation looks like a crash.

The guard covers activation only. A crash in a handler later is not attributed to a plugin.

**Safe mode.** `StartupAsync(safeMode: true)` lists plugins and applies pending operations, which only touch files, but the runtime refuses every activation.

## Load context rules

`PluginLoadContext` is one non-collectible context per plugin.

| Assembly | Resolves to |
| --- | --- |
| Contract, `Avalonia*` (including `AvaloniaEdit`), `FluentAvalonia*`, `FluentIcons*`, `CommunityToolkit.Mvvm`, `SkiaSharp*`, `HarfBuzzSharp*`, `MicroCom.*` | The host's copy whenever the host has that name, even if the plugin ships one. If the host's version is too low, the load fails: a parallel contract or Avalonia cannot work. |
| `System.*`, `Microsoft.Win32.*` | The host's copy when it can satisfy the requested version. A package the host lacks, or a newer version, stays private to the plugin. |
| Anything else, and a shared-prefix name the host does not ship (an Avalonia add-on) | The plugin's folder, through its own `<entry>.deps.json`. |
| Not in the deps file | Falls through to Default. A plugin can therefore bind to a library the host happens to ship, such as Core's dependencies. That is unsupported and can break on any app update. |
| Native libraries | The plugin's deps file, then the default search. |

**Single-file publish.** The app publishes as one self-contained file, where host assemblies are bundled and `Assembly.Location` is empty. The load context reads no host paths: falling through to Default finds bundled assemblies by name, and `AssemblyDependencyResolver` is built from the plugin's own path. `tests/PostFree.Plugins.SingleFileProbe` mirrors the app's publish settings and is run by the explicit `PluginSingleFileTests`, which publishes under `artifacts/plugin-probe/`:

```text
dotnet test --project tests/PostFree.Core.Tests -- --explicit only --filter-class *PluginSingleFileTests
```

**Building a plugin.** Set `<EnableDynamicLoading>true</EnableDynamicLoading>`, and reference the contract, Avalonia, FluentIcons and CommunityToolkit.Mvvm with `ExcludeAssets="runtime"` (plus `Private="false"` on project references). Use versions the host satisfies. Zip the build output with `plugin.json`. `tests/PostFree.Plugins.TestPlugin` is a working example.

## Trust model

**Plugins run with full trust, in-process, with the user's permissions.** The load context is for dependency isolation, not security. A plugin can read any file the user can, make network calls, and reach into host memory by reflection. The limits of the contract are a stability promise, not a security boundary.

- **The consent prompt warns; it is not a sandbox.** Say so plainly in the dialog. `PluginInspection.Warnings` carries the unsigned warning for every package.
- **The publisher is a claim.** There is no signing, so `publisher` is just text in the manifest.
- **Request hooks can read secrets.** They see the resolved request, including `Authorization` headers and other resolved values. The dialog should call out plugins that declare `requestHooks`.
- **A plugin can take the app down.** An unhandled exception on its own thread, a stack overflow or a native crash ends the process. Time budgets stop the host waiting; they do not stop the code.
- **Plugin data is local.** `DataFolder` is user-scope and never part of a workspace. Nothing about plugins is sent to the server.

## For the next stages of this work

All of this lives in `PostFree.Core.Plugins`, except that plugin-facing types are in `PostFree.Plugins`. Core has no default root and never reads `--no-plugins`: both come from the app.

### Shell and UI integration

Startup, off the UI thread, before any plugin UI:

```csharp
var catalog = new PluginCatalog(Path.Combine(appDataRoot, "plugins")); // appDataRoot is the app's own resolution (artifacts/appdata in dev)
var report = await catalog.StartupAsync(safeMode: args.Contains("--no-plugins"));
var runtime = new PluginRuntime(catalog, report, bridge);              // bridge : IPluginHostBridge
// report.CrashedPlugins and report.Problems: tell the user.
```

- Implement `IPluginHostBridge`: `ShowNotice`, `OpenDocumentAsync`, `Log`. They are called from any thread, so marshal with `Dispatcher.InvokeAsync`.
- Register contributions from entries with `State == PluginState.Enabled`, using `entry.Manifest.Contributions`. In safe mode, register none but still list everything.
- On first use: `var activation = await runtime.ActivateAsync(id, ct);`, then check `activation.Succeeded` and look up the handler by contribution id in `Commands`, `Panes`, `Documents`, `OptionsPages` or `HostActions`.
- Run commands and host actions through `runtime.InvokeAsync(id, "command say", budget, handler, ct)`. It never throws for plugin failures; check `Status` and `Error`.
- Call view factories on the UI thread inside your own try/catch and verify `result is Control`. Show an error in place of the view otherwise.
- Extensions window: `catalog.ScanAsync()` for what will apply at the next start, `runtime.Plugins` for what this run actually has. Show "restart required" where they differ. Actions: `SetEnabledAsync`, `UninstallAsync`, `CancelUninstallAsync`.
- Consent dialog: `PluginPackage.InspectAsync(path)` shows `Manifest`, `Errors` and `Warnings`, then `catalog.InstallAsync(path)`. Check `IsValid` on the result too. Check `PluginApiCompatibility.IsCompatible(manifest.ApiVersion, PluginApi.Version)` to warn before installing.
- Clean exit: `runtime.NotifyShutdown()`.
- Register plugin shortcuts in `Shortcuts/` so they show in the cheat sheet, and handle clashes with built-in ones.

Not verified yet: plugin XAML. Compiled XAML and `avares://` resources in a plugin assembly have not been run; only a control created in code has. Try it first, since Avalonia has to find the plugin's assembly from a non-default context.

### Request hooks and importers

- Discover from `Manifest.Contributions.RequestHooks` and `.Importers`. Activate lazily: `activation.RequestHooks[id]`, `activation.Importers[id]`. Importers declare `FileExtensions`.
- Map Core types to contract DTOs at the boundary and never pass Core types through. `PluginRequest`, `PluginResponse` and `PluginHeader` are the send-path types; `PluginHostInfo` carries no credentials.
- Always call through `runtime.InvokeAsync<T>(id, "hook sign", budget, ct => hook.BeforeSendAsync(request, ct), sendCt)`. On anything but success, keep the original request and send anyway. Null from `BeforeSendAsync` means unchanged.
- Choose the budget per call kind; the contract does not fix one. A hook's budget should be short, because it adds directly to send time, and nothing with no hooks may cost anything measurable.
- A hook only runs once its plugin has activated. Decide whether the first send waits for activation; activation has its own budget.
- `PluginRequest.Body` is bytes. File and multipart bodies may not be in memory at the point you call it. If that needs a contract change, nothing has shipped yet, so change it now and keep `PluginApi.Version` at 1.0.
- `PluginImportResult` is a tree of folders and requests. Write it through `WorkspaceStore` only, as `ImportDetector` does. An importer never touches the workspace itself.

## Deliberate limits

Each is marked with a `// NOTE:` in the code, with its upgrade path.

- `state.json` is read-modify-write under an in-process lock only, so two running instances can lose one edit in a window of milliseconds. Each write is atomic, so the file is never torn. A lock file would close it.
- Plugins activate concurrently, so a crash during one also disables any other mid-activation at that moment. Serial activation would pin the blame, but one hanging plugin would then hold up the rest for a whole budget.
- Uninstall keeps `.data/<id>`, so a reinstall finds its settings. The Extensions window could offer to delete it.
- Installing the version already installed is refused. Uninstall and restart first, or bump the version.
- Every package gets the unsigned warning. There is no signing.

## Measurements

Windows 11, Release, `Plugin_startup_scan` in `PerfTests`. All of it runs off the UI thread. The test assembly is not ReadyToRun, so the cold figure is mostly JIT.

| Case | Time |
| --- | --- |
| No plugins folder, first call | 1.7 ms |
| No plugins folder, warm | 25 us |
| 50 manifests, `StartupAsync`, first call (cold) | 114 ms |
| 50 manifests, `StartupAsync`, warm, best of 20 | 10.6 ms |
| 50 manifests, `ScanAsync`, warm, best of 20 | 7.8 ms |
