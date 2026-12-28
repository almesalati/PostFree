# Plugin system: plan and status

In-process .NET plugins, each in its own `AssemblyLoadContext`, Visual Studio style: a declarative manifest and lazy activation. Plugins install from local `.pfplugin` files only. There is no gallery and no network, and unsigned plugins are allowed with a warning. Enable, disable, install and uninstall all take effect after a restart; there is no live load or unload, and load contexts are not collectible.

## Status

| Layer | State |
| --- | --- |
| Contract (`src/PostFree.Plugins.Abstractions`) | Done |
| Manifest, package reader, installer, catalog, crash guard, load context, activation (`src/PostFree.Core/Plugins/`) | Done, with tests |
| Single-file publish | Verified on win-x64 by a real publish, including a plugin's compiled XAML in the real app; Linux and macOS not yet run |
| Shell: startup, registries, Extensions window, consent dialog, `--no-plugins` flag | Done, with tests |
| Request hooks in the send path, importers in the import flow | Done, with tests |
| Sample plugin (`samples/PostFree.Plugins.Sample`), packable contract | Done. See Author tools for how it is distributed |
| End-to-end on a real win-x64 published build | Run with the real app driven through Windows UI Automation and real key input; see End-to-end run |
| User guide, developer guide (`docs/site/user-guide/plugins.md`, `docs/site/developer/writing-plugins.md`) | Done |
| App state, status bar items, request menu entries, response viewers | Done, with tests |
| Contract 1.1: workspace access behind permissions, prompts, MCP tools | Done, with tests |
| Author tools: `dotnet new` template, `postfree-plugin` tool, `--plugin-dev` | Done, with tests. See Author tools. Published to GitHub Packages by `.github/workflows/packages.yml` with the next release |

## The contract

`PostFree.Plugins.Abstractions` references only the framework. It does not reference Core or Avalonia, and it exposes its own DTOs, so Core can change without breaking plugins. A test pins this.

- `PluginApi.Version` is major.minor. A plugin is compatible when the major matches and its minor is not above the host's. Additive changes bump the minor, breaking changes the major. Keep `<AssemblyVersion>` in the csproj in step; a test pins this too.
- `IPlugin.ActivateAsync(IPluginContext, CancellationToken)` is the entry point.
- `IPluginContext` gives the plugin's identity, a logger, its private data folder, the narrow `IPluginHost` services (show a notice, open a declared document, read the app state, subscribe to its changes, ask the user for text or a yes, fill the clipboard, use the open workspace) and one `Register*` method per contribution kind.
- `IRequestHook` and `IImporter` take contract DTOs and a cancellation token, so the host can run them under a time budget.
- View factories return `object`. It must be an Avalonia `Control`, and the host verifies that. Authors reference Avalonia themselves and get the host's copy at run time.

What stays additive:

- Members may be added to `IPluginContext`, `IPluginHost`, `IPluginLogger`, `IPluginWorkspace` and `IPluginStatusBarItem`, because only the host implements them.
- `IPlugin`, `IRequestHook` and `IImporter` are implemented by plugins, so a new member needs a default implementation.
- DTOs use `init` properties, not positional records, so adding a property is not a binary break.

### Unattended request hooks (1.2)

- `unattended` on a request hook also runs it in collection runs and local monitors. An app with an older contract would ignore it and send without the hook, so it requires `apiVersion` 1.2.
- An update that adds it lists it under what is new, like any other gain.

### Workspace access and MCP tools (1.1)

- `IPluginHost.Workspace` lists, sends and adds requests (`requests`) and reads and sets variables (`variables`). `permissions` in the manifest names what a plugin uses. `PluginContext` enforces it in one place, before the bridge is called, and the consent dialog shows it with the severity of request hooks.
- Permissions are consent and stability, not security: the trust model below doesn't change.
- `requests` includes secrets in effect, because a plugin can send `{{secret}}` anywhere. The consent text says so.
- A plugin's sends run no request hooks. A hook that sends would otherwise call itself.
- `mcpTools` are listed from the manifest, so listing them activates nothing. The first call does.
- An app with contract 1.0 ignores both properties, so using them requires `apiVersion` 1.1 and that app refuses the plugin instead of running half of it.
- The MCP server and `PluginHostBridge` share `WorkspaceViewModel.Automation.cs`.

The workspace store and view-models are deliberately not exposed, and secrets only through the `variables` permission. A hook does see resolved values, secrets included; see the trust model.

## Manifest

`plugin.json` at the root of the package. Unknown properties are ignored. `PluginManifest.Parse` returns per-field errors such as `contributions.commands[2].id`.

```json
{
  "id": "com.example.hello",
  "name": "Hello",
  "version": "1.2.0",
  "publisher": "Example",
  "description": "Says hello.",
  "apiVersion": "1.1",
  "entryAssembly": "Example.Hello.dll",
  "entryType": "Example.Hello.HelloPlugin",
  "contributions": {
    "commands": [{ "id": "say", "title": "Tools/Hello/Say hello", "icon": "Hand", "shortcut": "Ctrl+Alt+H" }],
    "panes": [{ "id": "pane", "title": "Hello", "icon": "Hand" }],
    "documents": [{ "id": "doc", "title": "Hello document" }],
    "optionsPages": [{ "id": "options", "title": "Hello" }],
    "hostActions": [{ "id": "greet", "title": "Greet host" }],
    "requestHooks": [{ "id": "sign", "title": "Sign requests" }],
    "importers": [{ "id": "hello-import", "title": "Hello files", "fileExtensions": [".hello"] }],
    "statusBarItems": [{ "id": "state", "title": "Hello", "icon": "Hand", "command": "say" }],
    "requestMenuItems": [{ "id": "greet-request", "title": "Say hello to this request", "icon": "Hand" }],
    "responseViewers": [{ "id": "hello-view", "title": "Hello view", "icon": "Hand", "contentTypes": ["application/x-hello", "image/*"] }]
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
| `command` (status bar item) | Optional. The id of a command in the same manifest. |
| `contentTypes` | At least one, each `type/subtype` or `type/*`. Not `*/*`: a viewer offered on every response would be a cost on every response. Matched on the media type alone, ignoring case and parameters. |

## Packages and install

A `.pfplugin` is a zip with `plugin.json` and the entry assembly at its root. Nothing in it is trusted. Every entry is checked before any is written:

- Rejected: `..` segments, absolute and drive paths, UNC paths, alternate data streams, device names, names ending in a dot or space, symlinks (Unix mode bits or the Windows reparse flag), and two entries for one file, including names differing only by case.
- Capped: 5,000 entries, 512 MB uncompressed and 1 MB for the manifest (`PluginPackageLimits`). Bytes are counted again while unpacking, because a zip's declared sizes can lie.

`PluginPackage.InspectAsync` validates without writing anything, for the consent dialog. `PluginCatalog.InstallAsync` validates again from one held-open file, unpacks into `.staging/<guid>`, then renames to the final folder. A failure leaves what is installed untouched. A bad package is reported in `PluginInspection.Errors` and does not throw. Inspection accepts a package for another API major and reports the manifest; install refuses it.

## Location

Plugins install under `<app data root>/plugins/<id>/<version>/`. The app data root is under the git-ignored `artifacts/` folder at the repo root when running from the repo (dev; `artifacts/appdata`), and `ApplicationData/PostFree/` in published builds. The app decides this: `PluginCatalog` takes the root as a required constructor argument, has no default, and never consults OS special folders. Tests pass a temp folder.

```text
<root>/state.json            enabled state, pending operations, crash bookkeeping
<root>/<id>/<version>/       an installed plugin
<root>/.data/<id>/           the plugin's private data, kept across updates, and across an uninstall unless the user asks to delete it
<root>/.staging/             temp folders and folders on their way out, emptied at startup
```

**Plugins are never discovered from or loaded out of a workspace.** A workspace is a git repo, so that would run a teammate's code on clone. The catalog has no workspace input, and a plugin or version folder that is a link is reported invalid, so a link cannot point it at one. The one exception to "installed location only" is `--plugin-dev`, which only the command line can turn on; see Author tools.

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

Uninstall and update are deferred because DLLs are locked on Windows. A pending operation is recorded and applied by `StartupAsync` before any load. Removal renames the folder into `.staging` first, so a plugin whose folder can't be renamed stays whole: it stays pending, is reported in `Problems`, and is retried at the next start. An update keeps the enabled state and clears a recorded fault.

An open file with no sharing blocks that rename, but a DLL loaded by another running instance does not (seen on Windows 11): the rename succeeds, the state record goes, what can be deleted is deleted, the loaded DLL stays in `.staging`, and a later start clears it. That instance keeps running what it has loaded.

**Deleting data.** `UninstallAsync(id, deleteData: true)` records `deleteData` beside `pendingUninstall`, and nothing is touched until the next start, because a running plugin may hold its data open. `StartupAsync` retires the plugin's folder first, then `.data/<id>` the same way, before any load. If the data folder won't move, the record stays, the problem is reported, and it is retried at the next start, by which time the plugin itself is gone. An install of that id is refused until a start has finished the job. The flag means nothing without `pendingUninstall`, and `CancelUninstallAsync` clears both. The id comes through the same validation as every other name in `state.json`, so a tampered id is dropped and can only ever name a folder directly under `.data`. A link there is removed as a link; what it points at stays.

**Versions.** `PluginVersion.Compare` orders versions by semantic versioning's rules, including prereleases, and has no limit on how large a number is.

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

**Building a plugin.** Set `<EnableDynamicLoading>true</EnableDynamicLoading>`, and reference the contract, Avalonia, FluentIcons and CommunityToolkit.Mvvm with `ExcludeAssets="runtime"` (plus `Private="false"` on project references). Use versions the host satisfies. Zip the build output with `plugin.json`. `samples/PostFree.Plugins.Sample` is the example to copy; `docs/site/developer/writing-plugins.md` walks through it.

## Trust model

**Plugins run with full trust, in-process, with the user's permissions.** The load context is for dependency isolation, not security. A plugin can read any file the user can, make network calls, and reach into host memory by reflection. The limits of the contract are a stability promise, not a security boundary.

- **The consent prompt warns; it is not a sandbox.** Say so plainly in the dialog. `PluginInspection.Warnings` carries the unsigned warning for every package.
- **The publisher is a claim.** There is no signing, so `publisher` is just text in the manifest.
- **Request hooks can read secrets.** They see the resolved request, including `Authorization` headers and other resolved values. The dialog should call out plugins that declare `requestHooks`.
- **Workspace access is declared.** See Workspace access and MCP tools. A plugin that reaches into host memory can go around it.
- **A plugin can take the app down.** An unhandled exception on its own thread, a stack overflow or a native crash ends the process. Time budgets stop the host waiting; they do not stop the code.
- **Plugin data is local.** `DataFolder` is user-scope and never part of a workspace. Nothing about plugins is sent to the server.

## For the next stages of this work

All of this lives in `PostFree.Core.Plugins`, except that plugin-facing types are in `PostFree.Plugins`. Core has no default root and never reads `--no-plugins`: both come from the app.

### Shell and UI integration

The app side is `PluginService.Shell.cs`, `PluginHostBridge.cs`, `MainViewModel.Plugins.cs`, `PluginDocumentTabViewModel.cs`, `ExtensionsViewModel.cs` and `PluginConsentViewModel.cs` under `src/PostFree.Desktop/ViewModels/Plugins/`, and `Views/Plugins/` in the Avalonia app.

**Startup.** `App.StartAsync` calls `PluginService.BeginStartup(<app data>/plugins, args)`, which runs `StartupAsync` on the pool and is not awaited there. `MainWindow.BuildOutAsync` awaits `PluginService.Ready` after the first frame, then adds contributions, reports `CrashedPlugins` and `Problems` as toasts, and opens the last workspace. `--no-plugins` is safe mode. `MainViewModel.Shutdown` calls `NotifyShutdown`.

**The bridge.** `PluginHostBridge` posts to the UI thread. Notices are toasts (`Ui.Notify`). Log lines go to the open workspace's console with the plugin's name as the source, and to the `--perf` log. They go through one queue and one dispatcher job at a time, so a plugin logging in a loop can't flood the UI thread; past 2,000 queued lines, new ones are dropped.

**Registries.** Everything comes from manifests and no plugin code runs until first use.

| Contribution | Where it shows | First use |
| --- | --- | --- |
| Command | `ShellCommand` list, so menus and the palette. A title with no `/` goes under `Tools/<plugin name>`. New top-level menus go before Help | Running it |
| Shortcut | `AppShortcuts.PluginKeys`, so the cheat sheet and Preferences > Keyboard, under the plugin's name, and a window key binding | Pressing it |
| Pane | The sidebar's tab strip and `View/Panels`. Dock tool id `plugin:<id>/<pane>` | The pane first showing |
| Document | `Tools/<plugin name>/<title>`, and `IPluginHost.OpenDocumentAsync`. Same plugin, document and argument selects the open tab | The tab first showing |
| Options page | One Preferences entry per plugin, its pages stacked, built when first selected | The entry first selected |
| Host action | `HostActions`, id `plugin:<id>/<action>`, order 1000, with `PluginHostInfo` and no credentials. Never the double-click action | Running it |
| Status bar item | The right side of the status bar, showing the manifest's title | Clicking it |
| Request menu entry | A request's right-click menu in the sidebar, under a separator, in a submenu with the plugin's name | Choosing it |
| Response viewer | A tab after the body's built-in views, on a response whose Content-Type matches | Picking the tab |

**Shortcuts.** A shortcut loses, and is reported on the plugin in the Extensions window, when a built-in or an earlier plugin (id order) has the chord, when it does not parse, or when it has no Ctrl, Alt or function key, because that would take keys from typing. Built-in keys are compared at their effective value, so a user's override counts.

**Saved layouts.** `DockShell.Apply` removes panes whose plugin is disabled, uninstalled or off in safe mode, wherever they are, and collapses what only held them, floating windows included. A pane the layout lacks is added as a tab beside the sidebar.

**Restored sessions.** A plugin tab stays in the session whether or not its plugin is there. If the plugin is gone, the tab says so when shown and offers no view, and it comes back to life if the plugin returns. Plugin tabs are not pre-built while hidden, because that would activate the plugin.

**Plugin views.** `PluginViewHost` activates on first attach, runs the factory on the UI thread inside try/catch, and accepts a `Control` that is not a `TopLevel`. Anything else shows an error in place of the view. A document's factory runs once per tab, and the view survives the shell evicting the tab's chrome. A pane's factory runs once per run and its view moves between hosts when Dock re-hosts it.

**Exceptions on the UI thread.** With a plugin active, `Ui.GuardAgainstPluginExceptions` handles a dispatcher exception whose stack has a frame from a plugin's load context: a toast and a log line on that plugin, and the app carries on. That covers click handlers, layout and anything a plugin posts. A plugin's own thread, a stack overflow and native crashes still end the app, as the trust model says.

**Commands and host actions** run through `Runtime.InvokeAsync` with no time limit, because the user started them and can cancel them. Any failure is a toast.

**Running commands.** `PluginService.Runs` lists what is running, and the status bar shows it on the right: the plugin and command, such as `Hello: Rebuild index`, with a ring and a Cancel button. With several it says `3 plugin commands running`, and clicking it lists each with its own Cancel. A run shows only after 300 ms, so a quick command shows nothing. Cancel cancels the token passed to `InvokeAsync` and ends the host's wait at once, during activation too. It isn't a failure, so no toast. A plugin that ignores the token keeps running in the background until the app closes, and the Cancel button's tooltip says so.

`MainViewModel.RunningPlugins` is null while nothing runs, so idle the status bar holds one empty `ContentControl`: no view, no binding to a list, no ring, no timer. With no active plugin nothing subscribes to it either. `Ui.OfferCancelAsync` stays with importers: it is a modal dialog, which suits a one-off import the user is waiting on and not a command that may run for an hour.

**Extensions window.** Tools > Extensions, also in the palette. It lists `catalog.ScanAsync()` and compares each entry's state with the startup report, using `runtime.Plugins` for faults so far. It does not compare against `runtime.Plugins` for "restart required", because an activation failing in this run changes nothing on disk. Restart closes the main window, which asks about unsaved work, and `Program.Main` starts the app again with `--restarted-from=<pid>` and without `--no-plugins`; the new process waits for the old one, up to 10 s, because a loaded plugin's DLLs block its uninstall.

The list has a search box and a state filter (All, Enabled, Disabled, Problems). Search is `FuzzyMatch` over the name and publisher, with every word having to match; a description has to contain the word, because scattered letters over 2,000 characters would match anything. A plugin waiting for a restart counts as what it is in this run. When nothing matches, the window says so and offers to clear both. Installing a plugin the filter would hide clears the filter.

Uninstall's confirmation has a checkbox to delete the plugin's data too, off by default, naming the folder and saying it can't be undone.

**Consent dialog.** Built on `InspectAsync`. It shows the publisher as unverified, every contribution in plain words (`PluginContributionText`, which the Extensions window shares), and always the warning that this is not a sandbox. A plugin with `requestHooks` gets a second warning that includes where hooks do not run; the Extensions window repeats that scope on the plugin. Errors or another contract version disable Install, and Install is never the default action.

**Updates.** `InstallFileAsync` scans the catalog and gives the dialog the installed entry, so it compares with what is on disk and not with a list that may be old.

| Package | The dialog says | Button |
| --- | --- | --- |
| Newer | `Update Hello from 1.0.0 to 1.1.0`, and that 1.0.0 stays until the restart | Update |
| Older | `Downgrade Hello from 1.1.0 to 1.0.0`, with a warning that the kept data may not suit it | Downgrade |
| The installed version, or the update already waiting | `Nothing to install`, and why | Install, disabled |
| Any version, with an uninstall pending | `Nothing to install`: restart first | Install, disabled |

The owner's rule: **an update must not quietly gain access to requests and secrets.** An update or downgrade that declares a request hook or a permission the version in place lacks gets the same error bar as a fresh install of a hook plugin, with the same warning, opening with `New in this version`. Anything else it didn't have goes in a `New in this version` warning bar above the trust warning. Contributions are compared by their plain-words text, so a new shortcut or file type counts, and new contribution kinds need no change here. With an update already waiting, the comparison is still with the version in place, so what the next start would newly run is never left out. An unreadable installed manifest counts as declaring nothing, so everything shows as new. What it drops is listed under `No longer in this version`.

### Plugin XAML

Verified: compiled XAML, compiled bindings, an `avares://` resource dictionary, style include and image, a nested plugin control, the host's resources, and at run time `AssetLoader.Open`, `AssetLoader.GetAssets` and `AvaloniaXamlLoader.Load(uri)`. `PluginXamlTests` runs these headless. A real win-x64 single-file publish with a real window also ran it, with the plugin's XAML tab as the restored active tab. No host change was needed: Avalonia finds an `avares://` assembly among all the loaded ones, in any load context.

To use it, a plugin adds `<AvaloniaUseCompiledBindingsByDefault>` if it wants that, and `<AvaloniaResource Include="Assets\**" />`. `.axaml` files compile by default. The `Avalonia` reference with `ExcludeAssets="runtime"` keeps the build tasks. `tests/PostFree.Plugins.TestPlugin` is the example.

**Limit.** `avares://` names an assembly by its simple name, process-wide, and the first one loaded wins, so give a plugin's assembly a name of its own, such as `Example.Hello`. Two plugins with an assembly of the same name would get each other's resources. A test pins this.

### Request hooks and importers

Both are done. The app side is `PluginService.Hooks.cs` and `PluginService.Importers.cs` under `src/PostFree.Desktop/ViewModels/Plugins/`.

**The send seam.** `RequestTabViewModel.SendCoreAsync` calls `PluginService.Current?.BeginSend(name)` and passes the result's `BeforeSend` to `RequestRunner.RunAsync`, which passes it to `HttpEngine.SendAsync`. The engine calls it once, after URL, headers, auth and body are resolved onto the outgoing `HttpRequestMessage`, before the timeout starts and the client is chosen.

- **Off by default, and only ever an argument.** Core has a `BeforeSendHook` delegate and no plugin knowledge on this path. No field or property holds one, so an engine can't be switched on for everyone. Nothing in Core passes one, and the server calls `MonitorRunner` without a `RunSend`. A test pins this.
- **Can't reach a saved request.** Hooks get a `PluginRequest` mapped from the message, and the result is written back onto the message, which exists only for this send. A plugin never gets the `RequestItem`, so the tab's editors, the saved model and the workspace file are out of reach. A post-response script's `pf.request` does not see a hook's change either.
- **No hook, no cost.** `BeginSend` caches the list from the manifests once. With none it returns null, allocating nothing, and no plugin activates. See Measurements.

**Scope.** A request tab's own HTTP or GraphQL send, including Send and download and sending through the local automation endpoint, which use the tab. Not a script's `pf.sendRequest`, OAuth2 token requests, or WebSocket, gRPC, SSE, Socket.IO and MQTT sessions. Collection runs and local monitors run only the hooks that declare `unattended` (contract 1.2), through `PluginService.SendInRunAsync`, which the app passes to `CollectionRunner` and `MonitorRunner` as a `RunSend`. There a failed hook is the request's error, and the run waits for the after-response hooks, so they can't pile up.

**First send.** It waits for activation, off the UI thread, and Cancel works during the wait. A signing hook skipped on the first send would send the wrong request without saying so. The wait happens once per run, only with a hook plugin enabled, and plugins activate concurrently, so the longest it can be is one activation budget (10 s). If activation fails or overruns, the request goes out without that hook and the console says so.

**Each hook.** Through `runtime.InvokeAsync` with a 2 s budget (`RequestHookSend.Budget`), in plugin id order and then manifest order, each seeing the last one's result. Null means unchanged. Budgets add up across hooks, and a hook that always hangs costs its budget on every send. On anything but success the request stays as it was, the send goes on, and the console has an error naming the plugin and the hook. These count as failures: a URL that isn't absolute http or https, an invalid method or header name, and a line break in a header value, which would otherwise fail the send. `Content-Length` from a hook is ignored and computed from the body.

**File and multipart bodies.** They stream from disk, and hooks don't read them. `Body` is empty and `StreamedBody` describes them (`file photo.png`, `multipart/form-data, 3 parts`). A hook can leave one alone, replace it by setting `Body`, or remove it by clearing `StreamedBody`, but can't read it, so it can't sign it. `PluginRequest.StreamedBody` is the one contract change, made before anything shipped, and `PluginApi.Version` stays 1.0.

**What hooks don't see.** Cookies from the jar and Digest or NTLM credentials, which are added later by the handler.

**The console.** `[info] Plugin "X", hook "Y" changed the request: the URL, the headers A, B, the body (now 12 bytes).` Parts and header names only, never a value, ahead of the request's own row. That row and the response pane's Request section show what was actually sent. Error text from a plugin has the request's header values and query masked first. A query API key stays masked in the shown URL when a hook rewrites it.

**After the response.** `AfterResponseAsync` runs in the background with the same budget, so a response shows without waiting for it. It gets the request as sent and the response as received, before any script changed it. A failure is added to the console later. It does not run when nothing came back.

**Importers.** `PluginService.Importers` comes from manifests, so listing them and adding them to the open dialog's filter runs no plugin code. The flow is `WorkspaceViewModel.ImportAsync` calling `PluginService.ImportAsync`.

- A file goes to the first plugin, in id order, that claims its extension. For `.json`, `.yaml`, `.yml` and `.txt`, a built-in format the content matches wins, so a plugin claiming `.json` can't take Postman files.
- The plugin activates on first use. The call runs on the pool through `runtime.InvokeAsync` with a 5 minute budget. If it takes over 300 ms a dialog offers Cancel, which ends the wait at once even if the plugin ignores its token.
- What comes back is copied and checked inside that budget (`PluginImportCheck`), because a plugin's own list type can hang or throw: at most 16 levels and 100,000 items, names non-blank, up to 200 characters, without control or formatting characters and not `.git`, a valid method, URL up to 64 KB, 500 headers without line breaks, a 32 MB body, 512 MB of text in all. A cycle stops at the depth limit, and the same folder listed repeatedly at the item limit.
- Anything else is a message to the user and nothing is written. On success the tree goes through `WorkspaceStore` under `WriteBatched`, as `ImportDetector` does. The store makes names safe for a path, and `SafeName` now also refuses device names such as `NUL`, for every importer.

### App state, status bar items, request menu entries and response viewers

The app side is `PluginService.Contributions.cs` and `PluginHostBridge.cs` under `src/PostFree.Desktop/ViewModels/Plugins/`, `PluginAppStateFeed.cs` in Core, and `PluginViewerTabs.cs` and `PluginViewHost.cs` under `Views/Plugins/`.

**App state.** `IPluginHost.GetAppStateAsync` returns a `PluginAppState`: workspace name, active environment's name and the selected tab's request as `PluginRequestInfo` (name, method, URL as written, with its unsaved edits). `PluginAppStateReader` is the one place these are filled, and a test pins the DTOs' property names, so a new field can't arrive without someone asking whether a plugin may see it.

- **What is never there.** Secrets, resolved variable values, headers, bodies, tokens and file paths. Variables stay `{{unresolved}}`. A user name or password written into the URL is removed, and a query value under a name that looks secret (the request diff's rule: `token`, `api_key`, `password` and so on) is masked unless it is just a variable. This is a limit of the contract, not a boundary: plugins run with full trust.
- **The method** is the protocol for a request with none, such as `WS` or `gRPC`.
- **Reading never blocks the UI thread.** The bridge reads with `Ui.InvokeAsync` and the caller awaits. On the UI thread it answers at once, so a view factory blocking on the task can't deadlock.

**Change notifications.** `IPluginHost.SubscribeAppState` calls back with the new state.

- **Costs nothing with no subscriber.** `PluginRuntime.AppState` is created by the first subscriber, and only then does the bridge install `PluginAppStateWatcher` on the view-models (`PropertyChanged` on the main view-model, the workspace and the selected request tab). It is removed when the last one leaves. There is no call on the typing or tab switching paths.
- **Coalesced.** A change only sets a flag on the UI thread. A pool task waits 100 ms (`PluginAppStateFeed.Coalesce`), reads the state once and delivers it. A state equal to the last one delivered to that subscriber is skipped.
- **Off the UI thread, one call at a time per subscriber,** through `runtime.InvokeAsync` with a 2 s budget. A change during a call is delivered after it, as the latest state. A subscriber that throws is logged and called again on the next change. One that never returns gets no more calls, so it can't take a pool thread per change, and nobody else waits for it.
- **No first call.** Read the current state with `GetAppStateAsync`.

**Status bar items.** The item shows the manifest's title from the moment contributions are added, and the plugin's text once it runs.

Show the title, not nothing: an item that shows nothing until its plugin activates could only appear by activating the plugin at startup, or never, since nothing else would make it appear. Startup costs and crash risk would then grow with each plugin that wants a status item. With the title, the item is there from the manifest and the plugin runs when the user asks for it.

- **The handle.** `RegisterStatusBarItem(id)` returns an `IPluginStatusBarItem`. `SetText` works from any thread. However often it is called, the UI thread gets one job at a time with the latest text, capped at 200 characters. Null goes back to the title.
- **A click** runs the item's `command`. An item with no command activates the plugin on the first click, so a plugin that only keeps its item up to date has a way to start. It stays on its title until something uses the plugin, which is the cost of not activating at startup.
- **No items, nothing built.** `PluginStatusItemsView` is added from code only when a plugin declares an item, so with none it isn't parsed on the first frame.

**Request menu entries.** Added to the sidebar's shared `RequestMenu` the first time it opens on a request, from manifests. The handler gets the saved request as `PluginRequestInfo`, built on the UI thread when the entry is chosen, and runs through the same `UseAsync` as a command. Entries stay out of the collection and folder menus.

**Response viewers.** `ResponseViewModel.PluginViewers` is read when the Body tab first shows, from manifests, on the UI thread: never while a response is built on the pool. `PluginViewerTabs` adds a `TabItem` per viewer after the built-in views, whose indexes don't change. Only a tab's selection attaches its content, and that is what activates the plugin.

- **Never the next response's view.** Picking a viewer isn't remembered, like Visualize, so an ordinary response afterwards activates nothing. Leaving a response for one without that viewer (a history entry, the original of a transformed response) goes back to a built-in view.
- **Large bodies.** `ToPluginResponse` wraps the body array without copying or decoding it, so handing over 64 MB costs the same as 64 bytes; a test pins that it is the same array. The factory still runs on the UI thread, where a viewer could read all of it. Past `ResponseViewModel.LargeBody` (2 MB, where the app itself stops formatting), the tab asks first, in place, and neither activates nor builds until "Open anyway". The contract tells authors to return a view at once and read the body off the UI thread; `ByteSummaryView` in the test plugin is the example. "Loading…" paints before the factory runs.
- **The view** is built once per response and viewer and kept (`IKeepsPluginView`, shared with document tabs), so switching views and rebuilding the pane keep its state.
- **Failures** show in place of the view through `PluginViewHost`: a throwing factory, an activation fault, a result that isn't a control. A viewer sees the response's headers and body, including `Set-Cookie`, and the consent dialog says so.

**No plugins, no cost.** `ViewersFor` allocates nothing with none declared, a test asserts it, and each shown response costs one empty check. See Measurements.

## Author tools

`docs/site/developer/writing-plugins.md` has the commands. This is how they fit together.

**Template.** `templates/PostFree.Plugin.Templates`, the sample's shape cut to one command and one pane. `dotnet pack` on it also packs the contract, and puts that `.nupkg` in the template, so a generated project restores from its own `contract-package/` through its own `nuget.config` and needs no path back to the repo. GitHub Packages wants a token even to read public packages, so this stays unless the contract is on nuget.org. `PluginTemplateTests` pins the versions the generated project asks for, and an explicit test there runs the newcomer's commands.

**Build support.** The contract package has `build/*.props` and `*.targets`, active only beside a `plugin.json`, and the tool in `tools/`. A plugin's build runs `postfree-plugin pack` on its output, so the install rules are build errors and there is nothing else to install. `dotnet run` starts the app with `--plugin-dev`. Neither adds a rule of its own.

**Versions.** The contract, tool and template share `PluginSdkVersion` in `Directory.Build.props`. GitHub Packages keeps a published version as it is and the workflow skips it, so a change to any of them, or to `src/PostFree.Core/Plugins`, needs a new number to reach anyone.

**Schema.** `docs/site/plugin.schema.json` is published with the docs and gives editors completion for `plugin.json`. A test compares its properties with the manifest's. The validator has the final word.

**Tool.** `src/PostFree.Plugins.Tool`, a `dotnet tool` with the command `postfree-plugin`, because authors already have the SDK that installs it, a CI job gets it in one line, and it stays out of the app's packages and out of Core. It compiles `src/PostFree.Core/Plugins/*.cs` in, rather than referencing Core. So the rules are one set of source files, and a new contribution kind or manifest field needs no change here, because everything goes through `PluginManifest.Parse` and `PluginContributions.Declared()`. Referencing Core would bring git, database and SSH libraries into a 150 KB tool that reads zips. So code in `Core/Plugins` can't use the rest of Core, and the tool's build fails if it does.

`PluginAudit` is the verdict plus warnings. It runs `Open`, `Inspect` and the contract check as `InstallAsync` does (`PluginApiCompatibility.Problem` is shared), then reads assemblies with `System.Reflection.Metadata`, so no plugin code is loaded. `PluginPackage.PackFolderAsync` zips a folder and inspects the result, which is how a folder gets the verdict of its package; it refuses a link rather than following it. A test runs the installer and the tool on the same bad packages and compares the words.

Whether a contribution is registered can't be known without running plugin code. The tool looks for each declared id among the string literals of the package's assemblies, says plainly that this is a guess, and the Extensions window has the real answer after activation.

`host-assemblies.txt` lists what the app ships, for the name clash check, because a tool can't ask an app it doesn't depend on. A test compares it with the app's deps file and fails, naming the assembly, when a package adds one.

**`--plugin-dev <folder>`, repeatable.** `PluginService.BeginStartup` reads it from the process's arguments and passes the folders to `StartAsync`. That is the only route: `App.StartAsync` passes `desktop.Args`, and a test pins that these are the only callers. Nothing is saved: no setting, no file, no state record. The app has no other way to start itself with arguments except `Program.StartAgain`, which repeats its own command line.

`PluginDevelopment` runs `PackFolderAsync` and `PluginAudit`, then `Extract`, for each folder, which is an install's path with a different destination. The copy goes to `<app data>/plugins-dev/runs/<pid>-<start ticks>-<unique>/<id>/<version>/`, and the entries replace any of the same id in the startup report, so `PluginRuntime`, the shell and the Extensions window treat them like any other plugin.

- **Locks.** Only the copy is loaded, so the build folder is never locked. A copy is removed at a later start, with or without the flag, once that process has gone. Without the flag and with nothing to remove, that is one `Directory.Exists` on the pool.
- **Data.** `<app data>/plugins-dev/data/<id>/`, kept between runs and apart from `.data/<id>`, because a development build must not read or change the data of the copy the author has installed.
- **State.** `PluginEntry.Development` makes the runtime skip the crash marker, so `state.json` is not written, or even created. A crash during activation isn't remembered, and the next start with the flag tries again.
- **Shadowing.** The installed plugin's files, state and data aren't touched. `ExtensionsViewModel` shows the development entry in its place, with no buttons, because each would act on the installed one.
- **`--no-plugins` wins.** No copy is made, and `Startup.Problems` says the flag was ignored. **Restart with plugins on** keeps the flag and so loads the plugin.
- **Restart.** `Program.RestartArguments` keeps the flag and its folder. A relative folder still works, because the new process inherits the working directory. `PositionalArguments` stops a build folder being taken for a workspace.
- **A bad folder** is an `Invalid` entry with the same per-field errors, keyed by the plugin's id when the manifest was readable, so a broken build doesn't quietly fall back to the installed copy. It's keyed by the folder's path otherwise.

## Deliberate limits

Each is marked with a `// NOTE:` in the code, with its upgrade path.

- The template carries the contract package because GitHub Packages needs a token to read. Publishing it on nuget.org would remove `contract-package/`, `nuget.config` and the target that bundles it.
- The host's assembly list is a file a test keeps honest, not something the tool can read from the app. An app package adding an assembly fails that test until the name is added.
- The tool's registration check is a text match against the code's string literals, so it can warn falsely and can miss. Following the IL to the `Register*` calls would narrow that, but only an activation proves it.
- A development plugin hides the row of an installed plugin of that id, so an update installed for it during that run doesn't show until a start without the flag. A second row would show it.

- With a second instance running, an uninstall can delete a plugin's files that instance has not loaded yet, so a lazily loaded dependency of that plugin fails there until it restarts. A lock file naming the instances using a plugin would hold the removal back.
- `state.json` is read-modify-write under an in-process lock only, so two running instances can lose one edit in a window of milliseconds. Each write is atomic, so the file is never torn. A lock file would close it.
- Plugins activate concurrently, so a crash during one also disables any other mid-activation at that moment. Serial activation would pin the blame, but one hanging plugin would then hold up the rest for a whole budget.
- Uninstall keeps `.data/<id>` unless the user ticks the box, so a reinstall finds its settings.
- Installing the version already installed is refused, and the consent dialog says so first. Uninstall and restart first, or bump the version.
- Every package gets the unsigned warning. There is no signing.
- A hook can't read a file or multipart body, so it can't sign one. A contract method to open the body as a stream would add that without changing what hooks see by default.
- A hook without `unattended` runs on a request tab's own send only, so a request it signs there goes out unsigned in a collection run or monitor. The Extensions window and the install prompt say so.
- A hook that always hangs adds its 2 s budget to every send, and is never switched off, because silently skipping a signing hook is worse than a slow send. A way to turn it off for the session, reported in the console, would address it.
- A pane of a disabled plugin leaves the saved layout, so enabling it again brings it back beside the sidebar rather than where it was. A side list of gone panes' places would keep it.
- The status bar shows that a command is running, not how far along it is, because the contract has no way to report progress. An `IProgress` passed to a handler would add it.
- After Cancel, a plugin that ignores its token keeps running and nothing shows it. The runtime could keep the entry as "stopping" until the work really ends.
- With no workspace open, a plugin's log lines reach only the `--perf` log. A buffer replayed into the next workspace's console would keep them.
- `avares://` resolves by simple assembly name, so plugins need distinct assembly names.
- The first plugin claiming an extension gets its files, with no way to choose. The import flow could ask when several claim one file.
- A key typed straight into a URL's query under an innocent name, such as `?key=abc`, reaches a plugin reading the app state. Only names that look secret are masked, because telling such a value from any other is guesswork. Secrets belong in variables, which stay unresolved.
- A status bar item with no command shows its title until something uses the plugin, because nothing activates it at startup. An opt-in activation event in the manifest could start such a plugin at idle, at a cost the consent dialog would have to state.
- A state subscriber that never returns silently gets no more calls for the rest of the run, with one timeout in the log. Dropping the subscription and saying so in the Extensions window would make it visible.
- A viewer asks before running on every response over 2 MB, even one built for large bodies. A manifest flag saying a viewer reads its body off the UI thread would skip the question.
- A viewer is matched on the Content-Type header only, so a response with a wrong or missing header doesn't offer it. Matching the app's sniffed `BodyKind` too would need a way to name kinds in the manifest.
- Masking a plugin's error text covers the request's header values and query. A plugin that encodes or logs a secret itself is not caught; the contract tells it not to, and it runs with full trust anyway.

## End-to-end run

On a real `dotnet publish -c Release -r win-x64` single-file build on Windows 11, with `POSTFREE_APPDATA` under `artifacts/`, driving the real window through Windows UI Automation with real mouse and key input, and a raw TCP listener recording what requests carried. The app was republished after each fix, and the list ran again on the last build, except the 5 s wait, which ran on the first build. None of the fixes touch that code.

| Step | Seen |
| --- | --- |
| Install through Extensions | Native file dialog, consent dialog with both warnings and Cancel focused, then "Installs at restart" |
| **Restart now** | The old process goes in about 0.3 s, the new one runs with `--restarted-from=<old pid>` and its other arguments, and the workspace reopens |
| With unsaved work | The Unsaved changes dialog appears. Cancel leaves the same process running, and Don't save restarts and keeps the draft |
| `--restarted-from` wait | With that process holding the DLL open for 5 s, the uninstall ran at 4.9 s, when it exited. With 22 s, the wait gave up at 10 s, the uninstall stayed pending with a message, and the next start finished it |
| Command, shortcut, pane, tab, options, host action | All work after the restart, including `Ctrl+Alt+Shift+H` from real key input. The DLL is not loaded until first use |
| Hook | A send from the tab carries `X-PostFree-Sample: 1` at the listener, the console names the plugin, and the request file is unchanged |
| Collection run | The same request, no header |
| Importer | `.pfsample` writes a collection with two requests |
| Disable and restart | Pane, menu, shortcut and hook are gone, the DLL is not loaded, and a restored tab says the plugin is not active |
| Uninstall and restart, DLL loaded | The folder is gone, `.staging` is empty, and `.data` is kept |
| `--no-plugins` | Toast and banner, no contributions, no header on a send, DLL not loaded. **Restart with plugins on** drops the flag |
| Crash in activation (`Environment.FailFast`) | The process dies, and the next start disables the plugin and shows the message |
| A copy built outside the repo from the packed contract | Installs and runs, compiled XAML included |

Not run: Linux and macOS, which can't be run here. `tests/PostFree.Plugins.SingleFileProbe` is the same check of the load path for those when a machine is available; the shell's restart has only run on Windows.

## Measurements

Windows 11, Release, `Plugin_startup_scan` in `PerfTests`. All of it runs off the UI thread. The test assembly is not ReadyToRun, so the cold figure is mostly JIT.

| Case | Time |
| --- | --- |
| No plugins folder, first call | 1.7 ms |
| No plugins folder, warm | 25 us |
| 50 manifests, `StartupAsync`, first call (cold) | 114 ms |
| 50 manifests, `StartupAsync`, warm, best of 20 | 10.6 ms |
| 50 manifests, `ScanAsync`, warm, best of 20 | 7.8 ms |

Sending with no hook, `Send_path_per_request` in `PerfTests`, against a handler that answers at once, before and after the seam. Three runs each, on a busy machine, so the time ranges overlap and only the bytes are exact. The 8 bytes are one more field in an async state machine that was already allocated; no object was added.

| Case | Before | After |
| --- | --- | --- |
| `HttpEngine.SendAsync`, per send | 6.8 to 10.2 us, 5,064 bytes | 6.9 to 9.4 us, 5,064 bytes |
| `RequestRunner.RunAsync`, per send | 43.7 to 72.8 us, 12,024 bytes | 41.9 to 68.3 us, 12,032 bytes |
| `PluginService.Current?.BeginSend`, no hook plugin | not there | 0 bytes over 100,000 calls (a test asserts it) |

Shell startup and paths with zero plugins, against the commit before the shell work. `--perf-auto` on the real Release build, a workspace of 2,000 requests, six runs each, alternating on a machine also running other builds. The first run of each set is dropped.

| Case | Before | After |
| --- | --- | --- |
| Process start to window shown, median | 1,293 and 1,282 ms | 1,322, 1,271 and 1,278 ms |
| Process start to workspace interactive, median | 1,850 and 1,780 ms | 1,860, 1,810 and 1,771 ms |

`Ui_paths_on_2000_requests` in `UiPerfTests`, Release, headless, three alternating runs each. Sorted values:

| Case | Before | After |
| --- | --- | --- |
| Tab switch, first show of a background tab | 129, 134, 134 ms | 120, 129, 156 ms |
| Tab switch, repeat | 54, 58, 68 ms | 40, 51, 67 ms |
| Send round trip median, 16 KB JSON, localhost | 51.2, 52.6, 55.1 ms | 49.2, 50.3, 51.5 ms |
| Open workspace | 513, 613, 632 ms | 540, 567, 589 ms |

The plugin manager, against the commit before it. `Ui_paths_on_2000_requests`, Release, headless, three alternating runs each, on a machine also running other agents' builds and tests. The ranges overlap on every line, so it shows no measurable change, and could not show a small one.

| Case | Before | After |
| --- | --- | --- |
| Window built and shown | 2,054 to 2,640 ms | 2,250 to 2,448 ms |
| Open workspace | 596 to 890 ms | 653 to 705 ms |
| Tab switch, first show of a background tab | 119 to 138 ms | 125 to 141 ms |
| Tab switch, repeat | 60 to 81 ms | 57 to 71 ms |

One run, same conditions: a search keystroke on 200 plugins with 1,750-character descriptions, in the shown window, has a median of 0.44 ms and a worst of 28 ms over 55. Beginning and ending a tracked command costs 4.9 us and 728 bytes, on top of the handler's own call.

With 20 plugins that each declare a pane, a document, an options page, a host action and two commands with a shortcut: `AddPluginContributions` is one 7 ms step on the UI thread, and the window shows at a median of 1,301 ms.

App state, status bar items, request menu entries and response viewers, with zero plugins, against the commit before them. Release, other builds running on the machine throughout. Run order matters here: whichever set ran second in a pair was slower, so the tables use balanced order.

The real app, `--perf`, a workspace of 2,000 requests, 12 pairs with each set first in half of them and a warm-up pair dropped. Pair differences ran from -592 to +305 ms, so this shows no measurable cost, not a gain.

| Case | Before, median | After, median | Paired difference, median |
| --- | --- | --- | --- |
| Process start to window shown | 1,266 ms | 1,219 ms | -11 ms |
| Process start to workspace interactive | 2,288 ms | 2,254 ms | -29 ms |

An earlier version kept a hidden `LazyContent` in the status bar's XAML and showed +49 and +72 ms to window shown, in both orders, so the items view is now added from code only when there are items.

Six runs each in ABBA order, the median of 150 samples per run, each sample being the action plus 6 rendered frames. Headless, 4 open tabs of a 2,000-request workspace. Sorted medians of the runs:

| Case | Before | After |
| --- | --- | --- |
| Idle, 6 frames (the control) | 26.5, 28.7, 29.6, 32.1, 35.0, 44.5 ms | 25.7, 27.3, 27.6, 28.3, 28.4, 29.4 ms |
| Tab switch, no response | 31.2, 31.9, 32.9, 33.8, 39.8, 40.5 ms | 29.4, 30.1, 30.9, 31.0, 33.3, 43.0 ms |
| Tab switch, with responses | 28.9, 31.4, 31.8, 32.0, 32.3, 40.0 ms | 27.7, 29.6, 29.8, 34.5, 35.1, 36.9 ms |
| Show a new response | 31.8, 35.5, 37.5, 37.9, 41.0, 44.9 ms | 31.7, 33.1, 33.9, 34.4, 35.5, 40.9 ms |

`Ui_paths_on_2000_requests`, eight runs each, half in each order: send round trip medians of 52 and 55 ms before, 56 and 53 ms after. Its repeat tab switch, one sample per run with 20 tabs open, averaged 61 ms before and 81 ms after across the orders, with overlapping ranges. The samples above don't reproduce that, but they have only 4 tabs, so that one case is not fully settled.
