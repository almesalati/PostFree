# Writing plugins

A plugin is a .NET 10 class library that PostFree loads in its own `AssemblyLoadContext`. It declares what it adds in a manifest, and the app builds its menus and panes from that manifest without running any plugin code. The code loads the first time something is used.

Start from the [template](#start-from-the-template): `dotnet build` checks the plugin and packs it, and `dotnet run` opens PostFree with it loaded. `samples/PostFree.Plugins.Sample` is a working plugin with one of every contribution kind, to read when you need a kind the template doesn't show. For how plugins look to a user, see [Plugins](../user-guide/plugins.md).

## Start from the template

Download `PostFree.Plugin.Templates.<version>.nupkg` from the [latest release](https://github.com/almesalati/PostFree/releases/latest) that has it, and install it once:

```shell
dotnet new install PostFree.Plugin.Templates.1.2.0.nupkg
```

Then, in any folder:

```shell
dotnet new postfree-plugin -n Example.Hello --id com.example.hello --display-name Hello
cd Example.Hello
dotnet run
```

PostFree opens with your plugin: try **Tools > Hello > Say hello** and the pane named Hello. Change the code, close PostFree and `dotnet run` again, or keep it open, build, and press **Restart** in its Extensions window.

| Command | What it does |
| --- | --- |
| `dotnet build` | Builds, checks the result with the app's own install rules, and writes `bin/package/com.example.hello-1.0.0.pfplugin`, which installs from **Tools > Extensions…**. Something the app would refuse, such as a bad field in `plugin.json`, fails the build; something that would fail later is a warning. |
| `dotnet run` | Builds, then starts PostFree with [`--plugin-dev`](#run-it-from-its-build-folder), for that run only. It finds PostFree where the installers put it. For a portable build or an AppImage, set the `POSTFREE_APP` environment variable to the executable. |

To debug, attach your debugger to the PostFree process.

| Option | Meaning |
| --- | --- |
| `-n` | The project, assembly and namespace name. Keep it your own: see [Assembly names](#packaging). |
| `--id` | Required. The plugin's id. A bad one fails the first build. |
| `--display-name` | The name users see. The default is the `-n` name. |
| `--publisher` | The publisher users see. The default is `Example`, so set it before you hand the plugin to anyone. |

The template carries the contract package, in `contract-package/`, and the project's `nuget.config` adds that folder as a source. So the project builds anywhere, including on a CI machine, with no account or token. To move to a newer contract, put the newer package in that folder and raise the version in the project.

**`plugin.json` completes as you type.** Its `$schema` line gives editors that read JSON Schema, such as Visual Studio, VS Code and Rider, the fields, their descriptions and most of the rules.

### Get the packages from GitHub Packages

| Package | What it is |
| --- | --- |
| `PostFree.Plugin.Templates` | The template, with the contract inside |
| `PostFree.Plugins.Abstractions` | The contract, with the build support and the checks |
| `PostFree.Plugins.Tool` | The [`postfree-plugin`](#check-and-pack-postfree-plugin) command |

All three are attached to releases, and are also on GitHub Packages. **GitHub Packages asks for a token even for public packages**: a personal access token (classic) with the `read:packages` scope. Add the source once:

```shell
dotnet nuget add source https://nuget.pkg.github.com/almesalati/index.json --name postfree --username <your GitHub name> --password <token>
dotnet new install PostFree.Plugin.Templates
dotnet tool install --global PostFree.Plugins.Tool
```

From a checkout of this repository, `dotnet pack templates/PostFree.Plugin.Templates` and `dotnet pack src/PostFree.Plugins.Tool` write all three to `artifacts/packages`.

## Check and pack: postfree-plugin

A plugin project runs these checks in every build, so you need the tool itself only for a package you didn't just build, or for a project that doesn't use the contract package's build support.

```shell
postfree-plugin validate bin/package/com.example.hello-1.0.0.pfplugin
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

`dotnet run` does this for you. To do it yourself, or to load several plugins, start the app with `--plugin-dev` and your build folder, once for each:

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

The contract is the `PostFree.Plugins.Abstractions` package. [Get it](#get-the-packages-from-github-packages) from GitHub Packages, or download it and add a `nuget.config` beside your project that lists its folder:

```xml
<configuration>
  <packageSources>
    <add key="postfree-local" value="path/to/packages" />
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
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="PostFree.Plugins.Abstractions" Version="1.2.0" ExcludeAssets="runtime" />
    <PackageReference Include="Avalonia" Version="12.1.4" ExcludeAssets="runtime" />
    <PackageReference Include="CommunityToolkit.Mvvm" Version="8.4.2" ExcludeAssets="runtime" />
  </ItemGroup>
</Project>
```

In a project with a `plugin.json` beside it, the package also sets up the build:

| Property | Default | Meaning |
| --- | --- | --- |
| `PluginPackageFolder` | `bin/package` | Where the `.pfplugin` goes |
| `PackPluginOnBuild` | `true` | `false` skips the check and the package |
| `PostFreeApp` | The installed app, or `POSTFREE_APP` | What `dotnet run` starts |
| `EnableDynamicLoading`, `AvaloniaUseCompiledBindingsByDefault` | `true` | Needed to load your private dependencies, and recommended for your views |

The sample's project looks different because it lives in this repository: it references the contract as a project, so it sets these up itself, and it has no versions, because the repository keeps them in `Directory.Packages.props`. The repository's `Directory.Build.props` also sets the target framework and the two language settings shown above.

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

`SamplePlugin.cs` also registers a right-click entry that sends the request and reports its tests, an MCP tool that lists requests over plain http, a response viewer for `text/plain`, and a status bar item that follows the active environment through `SubscribeAppState`.

Build and try it:

```shell
dotnet build samples/PostFree.Plugins.Sample
```

Then install `artifacts/plugins/PostFree.Plugins.Sample-1.0.0.pfplugin` from **Tools > Extensions…** and restart. **Tools > Sample plugin > Say hello**, or `Ctrl+Alt+Shift+H`, shows the greeting; change it on the plugin's Preferences page. Send a request from a tab, and the [console](../user-guide/console.md) names the header the hook added.

To start from it rather than the template: copy the folder, reference the contract as a package and delete the `PackPlugin` target, change the assembly name and root namespace, change `id`, `name`, `publisher`, `entryAssembly` and `entryType` in `plugin.json`.

## Manifest

`plugin.json` sits at the root of the package. Unknown properties are ignored, so a newer manifest still loads on an older app. A bad manifest gets errors per field, such as `contributions.commands[2].id`, in the consent prompt.

```json
{
  "$schema": "https://almesalati.github.io/PostFree/plugin.schema.json",
  "id": "com.example.hello",
  "name": "Hello",
  "version": "1.2.0",
  "publisher": "Example",
  "description": "Says hello.",
  "apiVersion": "1.2",
  "entryAssembly": "Example.Hello.dll",
  "entryType": "Example.Hello.HelloPlugin",
  "permissions": ["requests"],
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
    "responseViewers": [{ "id": "foo", "title": "Foo", "contentTypes": ["application/x-foo", "image/*"] }],
    "mcpTools": [{ "id": "count", "title": "Count requests", "description": "Counts the workspace's requests." }]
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
| `permissions` | Optional. `requests`, `variables` or both. See [Using the workspace](#contribution-kinds). Needs `apiVersion` 1.1. |
| contribution `id` | Letters, digits, `.`, `_`, `-`. Unique within its kind. |
| contribution `title` | Required. For a command it is a menu path, `Tools/Hello/Say hello`, where the last segment is the label. A title with no `/` goes under **Tools > *plugin name***. |
| `icon` | Optional. A [FluentIcons](https://github.com/davidxuang/FluentIcons) symbol name. The default is a puzzle piece. |
| `shortcut` | Optional, on commands. A key gesture such as `Ctrl+Alt+Shift+H`. See [Contribution kinds](#contribution-kinds). |
| `unattended` | Optional, on request hooks. `true` also runs the hook in collection runs and in monitors on the user's computer. Needs `apiVersion` 1.2. |
| `fileExtensions` | Required on importers. At least one, each starting with a dot. |
| `command` | Optional, on status bar items. The id of a command in the same manifest, run on click. |
| `contentTypes` | Required on response viewers. At least one, `type/subtype` or `type/*`. `*/*` is rejected. |
| `description`, `inputSchema` | On MCP tools, which need `apiVersion` 1.1. The description is required and tells the client when to use the tool. The schema is a JSON Schema with `"type": "object"`; leave it out for a tool with no arguments. |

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
| MCP tool | `RegisterMcpTool` | Off the UI thread, possibly concurrently | None: the user or the client can cancel it | A client calling it |
| Importer | `RegisterImporter` | Off the UI thread | 5 minutes | Importing a file it claims |

The other threads to know about:

- `ActivateAsync` runs off the UI thread, once per run of the app, within 10 seconds. Do slow work later, on first use.
- `IPluginHost` and `IPluginLogger` can be called from any thread.
- Anything your views do, such as click handlers and bindings, is on the UI thread, where the app's rule applies: no blocking and no file or network work there. Use `await`, as `SampleOptions` does.
- To touch a control from a handler off the UI thread, post to `Dispatcher.UIThread` yourself.

**Views.** A factory must return an Avalonia `Control` that isn't a `TopLevel`; anything else shows an error in its place. A document's factory runs once per tab, and a pane's once per run. Tabs are restored with the session, so `PluginDocumentRequest.Argument` is null when the user opened the tab. It holds what you passed to `IPluginHost.OpenDocumentAsync` otherwise; the same plugin, document and argument selects the tab already open. Opening a document needs an open workspace, and throws otherwise.

**Compiled XAML** works as in any Avalonia project, because `.axaml` files compile by default and the `Avalonia` reference keeps its build tasks with `ExcludeAssets="runtime"`. Add `<AvaloniaResource Include="Assets\**" />` for images and other assets. The app's resources, such as `TextFillColorSecondaryBrush`, are available to your views through `DynamicResource`.

**Reading the app's state.** `IPluginHost.GetAppStateAsync` returns a snapshot: the workspace's name, the active environment's name, and the selected request's id, name, method and URL. `SubscribeAppState` tells you when it changes, off the UI thread, one call at a time; a callback that never returns gets no more calls. The URL is as written, with `{{variables}}` unresolved, a user name and password removed, and query values under secret-looking names masked. A secret under an innocent name, such as `?key=abc`, can't be told apart and still reaches you. Headers, bodies, tokens and resolved values never do. "Selected" means the request in the selected tab, with unsaved edits; a request menu entry gets the saved request.

**Using the workspace.** `IPluginHost.Workspace` works with the open workspace through the app. Each member needs a permission in the manifest, which the install prompt shows the user, and throws `InvalidOperationException` without it:

| Permission | Allows |
| --- | --- |
| `requests` | `ListRequestsAsync`, `SendSavedAsync` (a saved request by id, with its auth, scripts and tests), `SendAsync` (any request; `{{variables}}` resolve) and `AddCollectionsAsync` (checked like an importer's result) |
| `variables` | `GetVariableAsync` and `SetVariableAsync`, on the active environment's current values. They can be secrets |

A send opens no tab and runs no request hooks. A failed request isn't an exception: look at `PluginRunResult.Error`. A request menu entry can send the request it was opened on:

```csharp
context.RegisterRequestMenuItem("check", async (request, ct) =>
{
    var run = await context.Host.Workspace.SendSavedAsync(request.Id, ct);
    context.Host.ShowNotice(run.Error ?? $"{run.Tests.Count(t => !t.Passed)} tests failed");
});
```

**Asking the user.** `PromptAsync` asks for a line of text and returns null on cancel, `ConfirmAsync` asks yes or no, and both show your plugin's name. `CopyTextAsync` fills the clipboard. They need no permission.

**MCP tools** are offered to MCP clients while the user has the [MCP server](../user-guide/mcp.md) on. A client sees the last part of your plugin's id and the tool's id, such as `hello_count`. Your handler gets the arguments as a JSON object, unchecked, and returns the text the client reads. Throw to report an error: the message reaches the client, so keep secrets out of it.

```csharp
context.RegisterMcpTool("count", async (arguments, ct) => $"{(await context.Host.Workspace.ListRequestsAsync(ct)).Count} requests");
```

**Status bar items** show the manifest's `title` from app start, because showing anything else would mean activating your plugin at startup. `IPluginStatusBarItem.SetText` replaces it once you have activated, and null goes back to the title. An item with no `command` activates your plugin on its first click, so a plugin that only keeps its item up to date has a way to start.

**Response viewers** appear as extra view choices on matching responses and are created only when chosen, so ordinary responses cost nothing and activate nothing. A viewer's factory gets a `PluginResponse`. Over 2 MB the user is asked first, because the factory runs on the UI thread. A viewer is never remembered as the next response's view.

**Running commands.** A command, host action or menu entry still going after 300 ms shows in the status bar with **Cancel**, which cancels your token. There is no way to report progress yet.

**Request hooks** get the request resolved, including secrets, and return a changed copy made with `with`, or null to leave it unchanged. A change affects that one send, and the saved request is out of reach. Hooks run on a request tab's own HTTP or GraphQL send. With `"unattended": true` in the manifest, a hook also runs on each request of collection runs and of monitors on the user's computer, where a failure of the hook is that request's error; the install prompt says so. Hooks never run on the server's monitors, `pf.sendRequest`, OAuth2 token requests or other session types. If your hook signs requests, tell your users where the same request goes out unsigned.

- The result is checked. A URL that isn't absolute http or https, an invalid method or header name, or a line break in a header value counts as a failure, and the request goes out unchanged with an error in the console. `Content-Length` from a hook is ignored and computed from the body.
- `Body` is empty for file and multipart bodies, which stream from disk. `StreamedBody` describes them. You can leave one alone, replace it by setting `Body`, or remove it by clearing `StreamedBody`, but you can't read it, so you can't sign it.
- Cookies from the jar and Digest or NTLM credentials are added later and aren't visible.
- `AfterResponseAsync` runs in the background, so a response never waits for it.

**Importers** return data and never write to the workspace. Throw to report a file that can't be imported; the message is shown to the user and nothing is written. A file goes to the first plugin in id order that claims its extension. For `.json`, `.yaml`, `.yml` and `.txt`, a built-in format that matches the content wins. What you return is checked before anything is written: at most 16 levels and 100,000 items; names not blank, up to 200 characters, without control or formatting characters and not `.git`; a valid method; a URL up to 64 KB; 500 headers without line breaks; a 32 MB body; 512 MB of text in all.

**Shortcuts.** A shortcut loses if a built-in or an earlier plugin (in id order) has the keys, counting any the user rebound, if it doesn't parse, or if it has no `Ctrl`, `Alt` or function key, because it would take keys from typing. A lost shortcut is listed under the plugin's problems in the Extensions window, and the command still works from the menu and the palette. Winning shortcuts appear in the cheat sheet and in Preferences under the plugin's name, where the user can rebind them. `Ctrl+Alt+Shift` with a letter is the least likely to collide.

**Exceptions.** A failing handler or hook becomes a message or a console error on your plugin, and the app carries on. So does an exception reaching the UI thread from your views. An exception on a thread you started, a stack overflow or a native crash ends the app.

## Packaging

A `.pfplugin` is a zip with `plugin.json` and your entry assembly at its root, plus everything else your build output holds. The contract package does it in every build, and `postfree-plugin pack` does the same from outside one. A project that references the contract some other way, as the sample does, can use a target of its own:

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
- **`apiVersion`** is the contract version you built against, which is `PluginApi.Version`, currently `1.2`. A plugin runs when the major matches and its minor isn't above the app's. A plugin that uses nothing from 1.2 can keep saying `1.1`, if it is also built against that contract, and run on older apps. Additive changes bump the minor; breaking changes bump the major. The package's version starts with the same two numbers.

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
- The contract has no access to the workspace's files or the app's view-models. Without permissions, a plugin gets names and a masked URL from `GetAppStateAsync`, and a hook sees resolved values only because they are part of the request.
- A plugin's log lines go to the open workspace's console and the `--perf` log. With no workspace open, only the `--perf` log gets them.
- Uninstall keeps the plugin's `DataFolder` unless the user asks to delete it, so a reinstall finds its settings.
- If the app stops during your activation, your plugin is disabled at the next start. The guard covers activation only: a crash later on isn't attributed to any plugin.
- The app checks your package's files and manifest, but it can't check what your code does.
