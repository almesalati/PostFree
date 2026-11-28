# Writing plugins

A plugin is a .NET 10 class library that PostFree loads in its own `AssemblyLoadContext`. It declares what it adds in a manifest, and the app builds its menus and panes from that manifest without running any plugin code. The code loads the first time something is used.

Start from the [template](#start-from-the-template), check your work with [`postfree-plugin`](#check-and-pack-postfree-plugin), and run it from its build folder with [`--plugin-dev`](#run-it-from-its-build-folder). `samples/PostFree.Plugins.Sample` is a working plugin with one of every contribution kind, to read when you need a kind the template doesn't show. For how plugins look to a user, see [Plugins](../user-guide/plugins.md).

## Start from the template

**The template, the tool and the contract aren't on NuGet yet.** Pack them from a checkout of this repository, once, and install what that writes to `artifacts/packages`:

```shell
dotnet pack templates/PostFree.Plugin.Templates
dotnet pack src/PostFree.Plugins.Tool
dotnet new install artifacts/packages/PostFree.Plugin.Templates.1.0.0.nupkg
dotnet tool install --global PostFree.Plugins.Tool --add-source artifacts/packages
```

Then, in any folder outside the repository:

```shell
dotnet new postfree-plugin -n Example.Hello --id com.example.hello --display-name Hello
cd Example.Hello
dotnet build
```

That writes `bin/package/Example.Hello-1.0.0.pfplugin`, which installs from **Tools > Extensions…** as it is. It adds **Tools > Hello > Say hello** and a pane named Hello.

| Option | Meaning |
| --- | --- |
| `-n` | The project, assembly and namespace name. Keep it your own: see [Assembly names](#packaging). |
| `--id` | Required. The plugin's id. The template doesn't check it, so a bad one shows up when you run `postfree-plugin validate`. |
| `--display-name` | The name users see. The default is the `-n` name. |
| `--publisher` | The publisher users see. The default is `Example`, so set it before you hand the plugin to anyone. |

The generated project needs no path back to this repository. The template carries the contract package it was packed with, in `contract-package/`, and the project's `nuget.config` adds that folder as a package source. When the contract reaches NuGet, delete both.

To replace an installed copy with a newer pack of the same version, run `dotnet new install` with `--force`, and `dotnet tool uninstall --global PostFree.Plugins.Tool` before installing the tool again.

## Check and pack: postfree-plugin

```shell
postfree-plugin validate bin/package/Example.Hello-1.0.0.pfplugin
postfree-plugin validate bin/Debug/net10.0
postfree-plugin pack bin/Debug/net10.0 -o dist
```

`validate` takes a folder or a `.pfplugin`. **Its errors are the verdict the app gives at install**, field by field, because it runs the app's own code: `PluginManifest.Parse`, the package inspection and the contract version check are compiled into the tool from the same source files. A folder is zipped to a temporary file first, so it is judged as its package will be, including a link inside it, which is refused rather than followed.

The one thing it doesn't tell you is whether this machine already has that version installed. The app refuses that too.

`pack` writes `<id>-<version>.pfplugin`, into the folder or to the `.pfplugin` file you name with `-o`, or into the current folder. It writes nothing if the app would refuse the result, and the same 5,000 entry, 512 MB and 1 MB manifest limits apply. It refuses to write inside the folder it packs.

| Exit code | Meaning |
| --- | --- |
| `0` | The app would install it. There may be warnings. |
| `1` | The app would refuse it. With `--strict`, warnings count too, and `pack` writes nothing. |
| `2` | Wrong arguments. |

For CI, `postfree-plugin validate <path> --strict`.

The tool loads and runs none of your code. It reads your assemblies as metadata, and warns about what the app would accept and then fail on:

| Warning | Why it fails later |
| --- | --- |
| The entry type is missing, abstract or static, has no public parameterless constructor, or doesn't implement `IPlugin` | Activation fails. |
| The entry assembly isn't a .NET assembly, or doesn't reference the contract | Activation fails. |
| The entry assembly references a newer contract than this tool has | It fails to load on an app with this contract. |
| The entry assembly references a newer contract than `apiVersion` says | An older app accepts it, then fails to load it. |
| The assembly's name is also one of the app's | `avares://` finds assemblies by simple name, so your XAML and assets can resolve to the app's. |
| A copy of something the app supplies, such as `Avalonia.Base.dll` | It is never loaded. Use `ExcludeAssets="runtime"`. |
| No `<entry>.deps.json` | Your private dependencies won't load. Set `EnableDynamicLoading`. |
| A declared id that appears nowhere in your code's text | It is probably never registered. |

**That last one is a guess, and the tool says so.** Registering happens when your code runs, so it can't be proved without running it. An id built at run time gets a false warning, and an id that appears in your code but is never registered gets none. The Extensions window reports what an activation really left unregistered.

The tool checks against the contract it was packed with, and its first line says which. Pack it from the same checkout as the app you are targeting.

## Run it from its build folder

So that you don't reinstall on every change, start the app with `--plugin-dev` and your build folder. Repeat the flag for more plugins:

```shell
PostFree --plugin-dev path/to/Example.Hello/bin/Debug/net10.0
```

From a checkout of this repository, that is `dotnet run --project src/PostFree.Avalonia -- --plugin-dev path/to/Example.Hello/bin/Debug/net10.0`.

- **There's no install prompt**, because you passed the flag. The Extensions window has a **Development mode** banner, and the plugin has a **Development** label. A message at startup says what loaded, or what didn't.
- **The build folder stays free to rebuild.** The app runs from a copy under its data folder, made at each start. Build while the app runs, then press **Restart** in the banner, which keeps the flag, and it copies the new build. Copies of runs that have ended are removed at the next start, with or without the flag.
- **It gets the same checks and runs the same way as an installed plugin.** A folder the app would refuse shows as invalid in the Extensions window, with the same per-field errors, and doesn't run. The warnings above are listed under its problems.
- **Its `DataFolder` is its own**: `plugins-dev/data/<id>` under the app data folder, kept between runs, so your settings survive a restart and a test run can't touch the data of the copy you have installed. Delete it to start clean.
- **It wins for that run.** With the same id as an installed plugin, the development build runs instead. The installed plugin's files, enabled state and data aren't touched, and it comes back when you start without the flag. The Extensions window has no enable, disable or uninstall buttons for a development plugin.
- **`--no-plugins` wins over it.** Nothing is copied, and a message says the flag was ignored.
- **A crash during activation isn't recorded.** The next start with the flag simply tries again.

This is the only way a plugin loads from anywhere but the installed location, so it is deliberately narrow: only the command line can turn it on. It is never saved to settings or any file and never read from a workspace, and the app has no setting for it. Without the flag, the plugin is gone.

## Trust model

Plugins run in-process with the user's full permissions, and there is no sandbox. The load context isolates dependencies, not privileges, and the limits of the contract are a stability promise rather than a security boundary. Be worthy of that trust:

- Never log or send what a request hook sees: it includes `Authorization` headers and other secrets.
- Keep data in `DataFolder`. It is private to the plugin and local to the machine, and it is never part of a workspace.

## Get the contract

The template sets all of this up. This section is for a project of your own.

The contract is the `PostFree.Plugins.Abstractions` package. **It isn't on NuGet yet.** Pack it from this repository and reference the local file:

```shell
dotnet pack src/PostFree.Plugins.Abstractions
```

That writes `artifacts/packages/PostFree.Plugins.Abstractions.1.0.0.nupkg`. Add a `nuget.config` beside your project that lists the folder holding it:

```xml
<configuration>
  <packageSources>
    <add key="postfree-local" value="path/to/artifacts/packages" />
  </packageSources>
</configuration>
```

Then reference it in your project. Everything the app supplies at run time is referenced with `ExcludeAssets="runtime"`, so you compile against it and ship no copy:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AssemblyName>Example.Hello</AssemblyName>
    <EnableDynamicLoading>true</EnableDynamicLoading>
    <AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>
  </PropertyGroup>
  <ItemGroup>
    <None Include="plugin.json" CopyToOutputDirectory="PreserveNewest" />
    <PackageReference Include="PostFree.Plugins.Abstractions" Version="1.0.0" ExcludeAssets="runtime" />
    <PackageReference Include="Avalonia" Version="12.1.4" ExcludeAssets="runtime" />
    <PackageReference Include="CommunityToolkit.Mvvm" Version="8.4.2" ExcludeAssets="runtime" />
  </ItemGroup>
</Project>
```

The sample's project looks different in two ways only because it lives in this repository: a project reference instead of the package, and no versions, because the repository keeps them in `Directory.Packages.props`. The repository's `Directory.Build.props` also sets the target framework and the two language settings shown above.

NuGet caches a package by its version, so after packing changed contract code under the same version, delete `postfree.plugins.abstractions` from your global packages folder.

`EnableDynamicLoading` writes the deps file through which the app finds your private dependencies. Leave out Avalonia and the toolkit if you have no views. Use versions the app can satisfy: if the app's copy is older than the one you compiled against, your plugin fails to load.

### What the app supplies

| Assemblies | Resolve to |
| --- | --- |
| The contract, `Avalonia*` (including `AvaloniaEdit`), `FluentAvalonia*`, `FluentIcons*`, `CommunityToolkit.Mvvm`, `SkiaSharp*`, `HarfBuzzSharp*`, `MicroCom.*` | The app's copy, even if you ship one. If the app's version is too low, the load fails. |
| `System.*`, `Microsoft.Win32.*` | The app's copy when it can satisfy the requested version; otherwise yours. |
| Everything else | Your plugin's folder, through its deps file. |
| Anything not in your deps file | Falls through to the app. Binding to a library the app happens to ship, such as its git or HTTP dependencies, works but is unsupported and can break on any update. |

## The sample, file by file

| File | What it shows |
| --- | --- |
| `plugin.json` | The manifest, declaring one of every kind. |
| `PostFree.Plugins.Sample.csproj` | The references above, and the target that writes the `.pfplugin`. |
| `SamplePlugin.cs` | The entry point: `ActivateAsync` registers a handler for each declared id. Read this first. |
| `SampleSettings.cs` | One setting kept in `DataFolder`, loaded during activation. |
| `SamplePane.axaml`, `.axaml.cs` | A pane in compiled XAML with a compiled binding, one of the app's brushes, and a button that opens the tab through `IPluginHost`. |
| `SampleOptions.axaml`, `.axaml.cs` | A Preferences page that edits and saves the setting. |
| `SampleRequestHook.cs` | A hook that adds the header `X-PostFree-Sample`. |
| `SampleImporter.cs` | An importer for a made-up `.pfsample` format, one `METHOD URL` per line. |

`SamplePlugin.cs` also registers a right-click entry on requests, a response viewer for `text/plain`, and a status bar item that follows the active environment through `SubscribeAppState`.

Build and try it:

```shell
dotnet build samples/PostFree.Plugins.Sample
```

Then install `artifacts/plugins/PostFree.Plugins.Sample-1.0.0.pfplugin` from **Tools > Extensions…** and restart. **Tools > Sample plugin > Say hello**, or `Ctrl+Alt+Shift+H`, shows the greeting; change it on the plugin's Preferences page. Send a request from a tab, and the [console](../user-guide/console.md) names the header the hook added.

To start from it rather than the template: copy the folder, change the assembly name and root namespace, change `id`, `name`, `publisher`, `entryAssembly` and `entryType` in `plugin.json`, and point `PluginPackageFolder` somewhere of your own.

## Manifest

`plugin.json` sits at the root of the package. Unknown properties are ignored, so a newer manifest still loads on an older app. A bad manifest gets errors per field, such as `contributions.commands[2].id`, in the consent prompt.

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
    "commands": [{ "id": "say", "title": "Tools/Hello/Say hello", "icon": "Chat", "shortcut": "Ctrl+Alt+Shift+H" }],
    "panes": [{ "id": "pane", "title": "Hello", "icon": "Beaker" }],
    "documents": [{ "id": "doc", "title": "Hello document" }],
    "optionsPages": [{ "id": "options", "title": "Hello" }],
    "hostActions": [{ "id": "greet", "title": "Greet host" }],
    "requestHooks": [{ "id": "sign", "title": "Sign requests" }],
    "importers": [{ "id": "hello-import", "title": "Hello files", "fileExtensions": [".hello"] }],
    "statusBarItems": [{ "id": "state", "title": "Hello", "icon": "Beaker", "command": "say" }],
    "requestMenuItems": [{ "id": "inspect", "title": "Inspect with Hello" }],
    "responseViewers": [{ "id": "foo", "title": "Foo", "contentTypes": ["application/x-foo", "image/*"] }]
  }
}
```

| Field | Rule |
| --- | --- |
| `id` | Required. Reverse-DNS, lower case, at least two parts, at most 128 characters. It names a folder, so path tricks and device names are rejected. |
| `version` | Required. `major.minor.patch` with an optional `-prerelease`. It names a folder. |
| `name`, `publisher` | Required, at most 100 characters. No control or formatting characters, because the consent prompt shows them. The publisher is shown as unverified. |
| `description` | Optional, at most 2,000 characters, same character rule. |
| `apiVersion` | Required. The contract version as `major.minor`. See [Versioning](#versioning). |
| `entryAssembly` | Required. A `.dll` file name at the package root, with no folder. |
| `entryType` | Required. Full type name; nested types use `+`. It implements `IPlugin` and has a public parameterless constructor. |
| contribution `id` | Letters, digits, `.`, `_`, `-`. Unique within its kind. |
| contribution `title` | Required. For a command it is a menu path, `Tools/Hello/Say hello`, where the last segment is the label. A title with no `/` goes under **Tools > *plugin name***. |
| `icon` | Optional. A [FluentIcons](https://github.com/davidxuang/FluentIcons) symbol name. The default is a puzzle piece. |
| `shortcut` | Optional, on commands. A key gesture such as `Ctrl+Alt+Shift+H`. See [Contribution kinds](#contribution-kinds). |
| `fileExtensions` | Required on importers. At least one, each starting with a dot. |
| `command` | Optional, on status bar items. The id of a command in the same manifest, run on click. |
| `contentTypes` | Required on response viewers. At least one, `type/subtype` or `type/*`. `*/*` is rejected. |

## Contribution kinds

Everything declared must be registered in `ActivateAsync`, by id. Registering an undeclared id or a duplicate throws `ArgumentException`, and left uncaught that fails the activation. A contribution declared but not registered is reported on the plugin in the Extensions window, and the rest of the plugin works.

| Kind | Register with | Runs on | Budget | First use |
| --- | --- | --- | --- | --- |
| Command | `RegisterCommand` | Off the UI thread | None: the user can cancel it | Running it |
| Sidebar pane | `RegisterPane` | Factory on the UI thread | Must be quick | The pane first showing |
| Document tab | `RegisterDocument` | Factory on the UI thread | Must be quick | The tab first showing |
| Options page | `RegisterOptionsPage` | Factory on the UI thread | Must be quick | The plugin's Preferences entry first selected |
| Host action | `RegisterHostAction` | Off the UI thread, once per selected host | None: the user can cancel it | Running it |
| Request menu entry | `RegisterRequestMenuItem` | Off the UI thread | None: the user can cancel it | Running it |
| Status bar item | `RegisterStatusBarItem` | `SetText` from any thread | | Its command, or the first click if it has none |
| Response viewer | `RegisterResponseViewer` | Factory on the UI thread | Must be quick | Choosing its tab on a matching response |
| Request hook | `RegisterRequestHook` | Off the UI thread, possibly concurrently | 2 seconds per call | The first send after the app starts |
| Importer | `RegisterImporter` | Off the UI thread | 5 minutes | Importing a file it claims |

The other threads to know about:

- `ActivateAsync` runs off the UI thread, once per run of the app, within 10 seconds. Do slow work later, on first use.
- `IPluginHost` and `IPluginLogger` can be called from any thread.
- Anything your views do, such as click handlers and bindings, is on the UI thread, where the app's rule applies: no blocking and no file or network work there. Use `await`, as `SampleOptions` does.
- To touch a control from a handler off the UI thread, post to `Dispatcher.UIThread` yourself.

**Views.** A factory must return an Avalonia `Control` that isn't a `TopLevel`; anything else shows an error in its place. A document's factory runs once per tab, and a pane's once per run. Tabs are restored with the session, so `PluginDocumentRequest.Argument` is null when the user opened the tab. It holds what you passed to `IPluginHost.OpenDocumentAsync` otherwise; the same plugin, document and argument selects the tab already open. Opening a document needs an open workspace, and throws otherwise.

**Compiled XAML** works as in any Avalonia project, because `.axaml` files compile by default and the `Avalonia` reference keeps its build tasks with `ExcludeAssets="runtime"`. Add `<AvaloniaResource Include="Assets\**" />` for images and other assets. The app's resources, such as `TextFillColorSecondaryBrush`, are available to your views through `DynamicResource`.

**Reading the app's state.** `IPluginHost.GetAppStateAsync` returns a snapshot: the workspace's name, the active environment's name, and the selected request's name, method and URL. `SubscribeAppState` tells you when it changes, off the UI thread, one call at a time; a callback that never returns gets no more calls. The URL is as written, with `{{variables}}` unresolved, a user name and password removed, and query values under secret-looking names masked. A secret under an innocent name, such as `?key=abc`, can't be told apart and still reaches you. Headers, bodies, tokens and resolved values never do. "Selected" means the request in the selected tab, with unsaved edits; a request menu entry gets the saved request.

**Status bar items** show the manifest's `title` from app start, because showing anything else would mean activating your plugin at startup. `IPluginStatusBarItem.SetText` replaces it once you have activated, and null goes back to the title. An item with no `command` activates your plugin on its first click, so a plugin that only keeps its item up to date has a way to start.

**Response viewers** appear as extra view choices on matching responses and are created only when chosen, so ordinary responses cost nothing and activate nothing. A viewer's factory gets a `PluginResponse`. Over 2 MB the user is asked first, because the factory runs on the UI thread. A viewer is never remembered as the next response's view.

**Running commands.** A command, host action or menu entry still going after 300 ms shows in the status bar with **Cancel**, which cancels your token. There is no way to report progress yet.

**Request hooks** get the request resolved, including secrets, and return a changed copy made with `with`, or null to leave it unchanged. A change affects that one send, and the saved request is out of reach. Hooks run only on a request tab's own HTTP or GraphQL send, not in collection runs, monitors, `pf.sendRequest`, OAuth2 token requests or other session types. If your hook signs requests, tell your users that the same request goes out unsigned from those.

- The result is checked. A URL that isn't absolute http or https, an invalid method or header name, or a line break in a header value counts as a failure, and the request goes out unchanged with an error in the console. `Content-Length` from a hook is ignored and computed from the body.
- `Body` is empty for file and multipart bodies, which stream from disk. `StreamedBody` describes them. You can leave one alone, replace it by setting `Body`, or remove it by clearing `StreamedBody`, but you can't read it, so you can't sign it.
- Cookies from the jar and Digest or NTLM credentials are added later and aren't visible.
- `AfterResponseAsync` runs in the background, so a response never waits for it.

**Importers** return data and never write to the workspace. Throw to report a file that can't be imported; the message is shown to the user and nothing is written. A file goes to the first plugin in id order that claims its extension. For `.json`, `.yaml`, `.yml` and `.txt`, a built-in format that matches the content wins. What you return is checked before anything is written: at most 16 levels and 100,000 items; names not blank, up to 200 characters, without control or formatting characters and not `.git`; a valid method; a URL up to 64 KB; 500 headers without line breaks; a 32 MB body; 512 MB of text in all.

**Shortcuts.** A shortcut loses if a built-in or an earlier plugin (in id order) has the keys, counting any the user rebound, if it doesn't parse, or if it has no `Ctrl`, `Alt` or function key, because it would take keys from typing. A lost shortcut is listed under the plugin's problems in the Extensions window, and the command still works from the menu and the palette. Winning shortcuts appear in the cheat sheet and in Preferences under the plugin's name, where the user can rebind them. `Ctrl+Alt+Shift` with a letter is the least likely to collide.

**Exceptions.** A failing handler or hook becomes a message or a console error on your plugin, and the app carries on. So does an exception reaching the UI thread from your views. An exception on a thread you started, a stack overflow or a native crash ends the app.

## Packaging

A `.pfplugin` is a zip with `plugin.json` and your entry assembly at its root, plus everything else your build output holds. The template and the sample do it with one target and no extra package, and `postfree-plugin pack` does the same from outside a build:

```xml
<Target Name="PackPlugin" AfterTargets="Build">
  <MakeDir Directories="$(PluginPackageFolder)" />
  <ZipDirectory SourceDirectory="$(OutDir)" DestinationFile="$(PluginPackageFolder)$(AssemblyName)-$(PluginVersion).pfplugin" Overwrite="true" />
</Target>
```

Nothing in a package is trusted, and every entry is checked before any is written. These are rejected: `..` segments, absolute, drive and UNC paths, alternate data streams, device names, names ending in a dot or space, symlinks, and two entries for one file, including names differing only by case. The limits are 5,000 entries, 512 MB uncompressed and 1 MB for the manifest.

A plugin with a native dependency ships it under `runtimes/<rid>/native/`, for each platform it supports, as the build output lays it out.

**Assembly names must be distinct.** `avares://` finds an assembly by its simple name, process-wide, and the first one loaded wins. Two plugins with an assembly of the same name get each other's XAML and assets. Name your assemblies after yourself, as in `Example.Hello`, and don't keep `PostFree.Plugins.Sample` in a copy.

Plugins are unsigned, so every package gets the unverified publisher warning.

## Versioning

- **Your plugin's `version`** names its folder. Installing another version replaces the old one at the next start and keeps its enabled state and data. Installing the version already installed is refused, so bump it on every package you hand out.
- **`apiVersion`** is the contract version you built against, which is `PluginApi.Version`, currently `1.0`. A plugin runs when the major matches and its minor isn't above the app's. Additive changes bump the minor; breaking changes bump the major. The package's version starts with the same two numbers.

## Budgets

| What | Budget | Past it |
| --- | --- | --- |
| `ActivateAsync` | 10 seconds | The plugin is marked as failed for this run, and the next start tries again |
| Commands, host actions, request menu entries | None | It stays in the status bar until it ends or the user chooses **Cancel** |
| `BeforeSendAsync`, `AfterResponseAsync` | 2 seconds, per call | The request goes out without that hook's change, with an error in the console |
| Importers | 5 minutes | A message to the user, and nothing is written. After 300 ms a dialog offers Cancel |

The token you are handed is cancelled when the budget ends or the user cancels. Either stops the app waiting; neither stops your code. Code that ignores the token keeps its thread until it returns or the app exits. A hook that always hangs costs its 2 seconds on every send, and it stays on, because silently skipping a signing hook is worse than a slow send. So honour the token.

## Limits

- Enable, disable, install, update and uninstall take effect after a restart. There is no live load or unload, for a development plugin either.
- The contract has no access to the workspace's files, to secrets as such, or to the app's view-models. `GetAppStateAsync` gives names and a masked URL. A hook sees resolved values only because they are part of the request.
- A plugin's log lines go to the open workspace's console and the `--perf` log. With no workspace open, only the `--perf` log gets them.
- Uninstall keeps the plugin's `DataFolder` unless the user asks to delete it, so a reinstall finds its settings.
- If the app stops during your activation, your plugin is disabled at the next start. The guard covers activation only: a crash later on isn't attributed to any plugin.
- The app checks your package's files and manifest, but it can't check what your code does.
