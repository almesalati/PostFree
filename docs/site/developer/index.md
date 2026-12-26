# Architecture

PostFree is a .NET 10 solution with one UI-free library shared by a desktop app and a server. This page describes how the pieces fit together and the rules the code follows. For the commands to build, run and test it, see [Building](building.md) and [Testing](testing.md).

## Projects

The solution file is `PostFree.slnx`.

| Project | Kind | References | Role |
| --- | --- | --- | --- |
| `src/PostFree.Core` | Class library | (none) | Model, storage, HTTP engine, scripting, gRPC, git, import, mocks, text tools, server client. No UI code. |
| `src/PostFree.Avalonia` | Desktop app (`PostFree.exe` / `PostFree`) | `PostFree.Core` | The cross-platform desktop app: Avalonia 12, FluentAvaloniaUI, FluentIcons, AvaloniaEdit, Dock.Avalonia, CommunityToolkit.Mvvm; Avalonia.HtmlRenderer (MIT) and PDFtoImage (MIT, PDFium Apache-2.0) for the response Preview. |
| `src/PostFree.Server` | ASP.NET Core web app | `PostFree.Core` | The optional collaboration server. |
| `src/PostFree.Plugins.Abstractions` | Class library, packable | (none) | The plugin contract. See [Writing plugins](writing-plugins.md). |
| `src/PostFree.Plugins.Tool` | `dotnet tool`, packable | Contract, and Core's plugin source files compiled in | The `postfree-plugin` command for plugin authors. Not part of the app's packages. |
| `templates/PostFree.Plugin.Templates` | Template package, packable | (none) | `dotnet new postfree-plugin`, carrying the contract package. Not part of the app's packages. |
| `samples/PostFree.Plugins.Sample` | Plugin | Contract | A sample plugin with every contribution kind. Not part of the app's packages. |
| `tests/PostFree.Core.Tests` | xUnit v3 | `PostFree.Core` | Library tests and benchmarks. |
| `tests/PostFree.Avalonia.Tests` | xUnit v3, Avalonia headless | `PostFree.Avalonia` | App, view-model and UI performance tests. |
| `tests/PostFree.Server.Tests` | xUnit v3, Testcontainers | `PostFree.Server` | Server integration tests against PostgreSQL. |

```mermaid
graph LR
  Core[PostFree.Core]
  App[PostFree.Avalonia]
  Server[PostFree.Server]
  Shared["src/PostFree.Desktop<br/>ViewModels/, Shortcuts/, AppSettings.cs"]
  App --> Core
  Server --> Core
  Shared -. linked source .-> App
  CoreTests[PostFree.Core.Tests] --> Core
  AppTests[PostFree.Avalonia.Tests] --> App
  ServerTests[PostFree.Server.Tests] --> Server
```

### Shared view-model source

The desktop app's view-models, its shortcut registry and its settings class live in `src/PostFree.Desktop`:

- `src/PostFree.Desktop/ViewModels/` (all view-models)
- `src/PostFree.Desktop/Shortcuts/` (the shortcut registry, except `Shortcuts.Wpf.cs`)
- `src/PostFree.Desktop/AppSettings.cs`

`PostFree.Avalonia.csproj` compiles them as linked source (`<Compile Include="..\PostFree.Desktop\ViewModels\**\*.cs" Link=... />`). Edit them there; they are part of the Avalonia app. The rest of `src/PostFree.Desktop` is a retired reference that is not in the solution and does not need to build.

Because of this, the app's root namespace is `PostFree.Desktop`: view-models are in `PostFree.Desktop.ViewModels`, views in `PostFree.Desktop.Views`, and the app's `Ui`, `Perf` and `Program` classes in `PostFree.Desktop`.

## PostFree.Core

Core targets `net10.0` and has no UI dependency, so the server uses it too. Its namespaces:

| Namespace | Responsibility |
| --- | --- |
| `PostFree.Core.Model` | The on-disk contract: `Workspace`, `WorkspaceInfo`, `Folder`, `RequestItem`, `EnvironmentModel`, `MonitorModel` and their nested types. See [File reference](../workspace-format/files.md). |
| `PostFree.Core.Storage` | `WorkspaceStore` (every workspace file read and write), `ModelJsonContext` (source-generated JSON), `ResponseHistory`, `WorkspaceLock`. |
| `PostFree.Core.Http` | `HttpEngine` (sending, auth, OAuth2 tokens), `VariableContext` (variable scopes and `{{...}}` resolution), `CookieJar`, `LocalState`, `SecretProtector`, `WebSocketSession`, `ContentSniffer` (body type from Content-Type and the first bytes), dynamic variables, prompts, HTTP options. |
| `PostFree.Core.Scripting` | Jint-based `pf.*` script engine, `RequestRunner`, `CollectionRunner`, script completions and sandbox options. |
| `PostFree.Core.Grpc` | Dynamic gRPC: schema from server reflection or `.proto` files, JSON ↔ protobuf codec, sessions, message templates. |
| `PostFree.Core.Git` | `GitSync` (LibGit2Sharp): init, clone, commit, pull, push, branches, merges, diffs, history. All git calls live here. Also `LocalPullRequests`. |
| `PostFree.Core.Import` | Postman, Insomnia, OpenAPI and cURL importers, and format detection. |
| `PostFree.Core.Mocks` | `MockMatcher` (request → saved example) and `LocalMockServer`. The server's hosted mocks use the same matcher. |
| `PostFree.Core.Text` | JSONPath filter, fuzzy matching, bulk key-value text, request and text diffs. |
| `PostFree.Core.Server` | Server DTOs (`Contracts.cs`), `PostFreeClient` (REST), `RealtimeClient` (SignalR). |
| `PostFree.Core.CodeGen` | Code snippets generated from what `HttpEngine` would send. |

Core is a library called from the UI thread, so it never resumes on the caller's context: every `await` uses `ConfigureAwait(false)`. This is enforced, not just a convention: `src/PostFree.Core/.editorconfig` sets `CA2007` to `error`, and the build treats warnings as errors.

The generated API reference is under [API reference](../api/index.md).

## The desktop app

### The Ui seam

View-models never touch Avalonia types directly for app-level services. They call the static `Ui` class (`src/PostFree.Avalonia/Ui.cs`), the only UI-framework seam they use. Everything on it is asynchronous or posts, so nothing blocks the UI thread.

| Area | Members |
| --- | --- |
| Dispatcher | `CheckAccess`, `Post`, `InvokeAsync`, `YieldAsync` (let input and rendering run), `StartTimer`, with a `UiPriority` |
| Clipboard | `CopyTextAsync` |
| Dialogs and windows | `ConfirmAsync`, `ChooseAsync`, `AlertAsync`, `ShowDialogAsync` (modal window for a view-model), `Show` / `Close` (modeless window for a view-model), `NotifyError` (toast) |
| Files | `PickOpenFileAsync`, `PickOpenFilesAsync`, `PickSaveFileAsync`, `PickFolderAsync`, `OpenFolderAsync` |
| Appearance | `ApplyTheme`, `SetDensity`, `ApplyPreferences` |
| Other | `AppDataPath`, `DecodeImage`, `EditCommand` (Undo, Cut, Paste and so on for the focused editor), `CloseMainWindow`, `OnExit` |

Views are in `src/PostFree.Avalonia/Views`, value converters in `Converters/`, and every binding is compiled (`x:DataType`, `AvaloniaUseCompiledBindingsByDefault`). The design system (tokens, light and dark theme dictionaries, density dictionaries and the style-class catalogue at the top of `Themes/Controls.axaml`) is in `Themes/`.

### The workspace mutation funnel

`WorkspaceViewModel` (a set of partial classes in `src/PostFree.Desktop/ViewModels/WorkspaceViewModel*.cs`) is the single source of truth for one open workspace. Every change to the workspace model, whether a local edit, a reload after a git pull or a teammate's realtime edit, goes through it.

| Partial | What it owns |
| --- | --- |
| `WorkspaceViewModel.cs` | The loaded `Workspace`, its `WorkspaceStore`, `HttpEngine`, `RequestRunner`, tabs, environments and `LocalState`. |
| `WorkspaceViewModel.State.cs` | The Id indexes, `Committed`, the `ApplyRemoteChange` / `ApplyRemoteDelete` / `ApplyRemoteMove` entry points and the full reload after a pull. |
| `WorkspaceViewModel.Sync.cs` | Debounced auto-commit (`Changed`), sync with the remote, exit flush. |
| `WorkspaceViewModel.Session.cs` | `.postfree/session.json`: open tabs and their drafts. |
| `WorkspaceViewModel.Drafts.cs` | The live list of tabs with unsaved changes, Save all, Discard all. |
| `WorkspaceViewModel.Local.cs` | Loading local state, cookies and the session; the mock server. |
| `WorkspaceViewModel.Branches.cs`, `.Diff.cs`, `.Sidebar.cs`, `.Prompts.cs` | Branches, diffs, the sidebar, `{{$prompt}}` answers. |

How a change flows:

- **Id indexes.** Two dictionaries keyed by item id, one to the model item (`FindItem`) and one to its tree node view-model (`FindNode`). Model objects keep their identity across reloads and remote changes; a reload updates them in place, matched by id.
- **Local edits.** After a change has been written through `WorkspaceStore`, `Committed` refreshes the affected tree node (or re-syncs the tree), broadcasts a `WorkspaceChanged` message through CommunityToolkit's `WeakReferenceMessenger`, queues an auto-commit with `Changed(message)`, and schedules a session save.
- **Auto-commit.** `Changed` collects commit messages; changes within the commit delay (`Preferences.CommitDelaySeconds`, 2 seconds by default) of each other become one commit (`"<first> and N more"` with the full list in the body when there are several). The commit runs on the thread pool through `RunGitAsync`, which serializes every git operation on the workspace. On exit, `FlushOnExit` writes the session and makes the pending commit on a foreground thread, so the window never waits on git and nothing is lost.
  With `AutoCommit` off (Preferences > General > Git, applied live through `PreferencesViewModel`), `Changed` keeps the messages as `SuggestedCommitMessage` and schedules a debounced `RefreshUncommittedAsync` instead: one `GitSync.ChangedFileCount` on the pool for the status bar's `UncommittedCount`, then `WorkingTreeChanged`, which reloads an open Uncommitted changes window. `FlushCommitAsync` and `FlushOnExit` commit nothing; `CommitAsync` and `DiscardAsync` (the window's commit area) go through `RunGitAsync`. Branch switch, merge and sync call `ResolveUncommittedAsync` to ask instead of committing silently (`GitSync.Sync(commitPending: false)`, `GitSync.Checkout(carryChanges: true)`).
- **Remote changes.** `ApplyRemoteChange(relativePath, json)`, `ApplyRemoteDelete(relativePath)` and `ApplyRemoteMove(oldPath, newPath)` write the file, then update the live model in place and publish `WorkspaceChanged` with `Remote = true`. Clean tabs refresh; tabs with unsaved edits get a conflict bar. When a change can't be placed (unknown parent folder, bad JSON, a path outside the workspace), they return `false` and a full reload from disk catches up.

### Talking to the server

The server is optional; the app works fully offline. When a workspace is linked to a server, three channels are used, all from `PostFree.Core.Server` and `PostFree.Core.Git`:

| Channel | Client | Used for |
| --- | --- | --- |
| REST (JSON over HTTP) | `PostFreeClient` | Sign-in and tokens, workspaces, members, invites, branches, pull requests, hosted mocks, monitors, admin. Bearer access tokens are refreshed automatically shortly before expiry or after a 401. |
| Git over HTTP | `GitSync` | The workspace repository at `/git/<workspace id>.git`. The access token is the password (any user name). |
| Realtime (SignalR) | `RealtimeClient` | The `/hubs/workspace` hub: presence, item changed / deleted / moved, pushes, pull request and branch changes. |

Git is the source of truth. Realtime messages are not persisted by the server; they only make open clients converge before the next sync. In the app, `RealtimeSession` sends local file changes (from `WorkspaceStore.Mutated`) to teammates and applies theirs through the `ApplyRemote*` funnel; a push to the current branch triggers a quiet sync. `MainViewModel` also runs a quiet auto-sync every 60 seconds while signed in. `ServerSession` keeps the sign-in (see [Local state](../workspace-format/local-state.md#application-data)).

## Threading rules

The UI thread only applies results. The rules:

- File I/O, git, JSON parsing of large data, imports and network work run off the UI thread (`Task.Run` or async I/O); results are applied on it with `Ui.InvokeAsync` / `Dispatcher.InvokeAsync`, never the blocking `Invoke`.
- No single UI-thread step may take longer than about 50 ms. Long UI-thread work is sliced and yields to input and rendering (`Ui.YieldAsync`).
- No `.Result` or `.Wait()` on the UI path.
- Core always uses `ConfigureAwait(false)` (CA2007 is an error in Core).

[Performance](performance.md) describes the tools that check this.

## The server

`src/PostFree.Server` is an ASP.NET Core minimal-API app organized in vertical slices: each feature has a folder under `Features/` with an endpoint class implementing `IEndpointGroup`. `MapEndpoints` (in `Common/Endpoints.cs`) finds every `IEndpointGroup` by reflection at startup, so adding a feature never changes `Program.cs`.

| Folder | Contents |
| --- | --- |
| `Features/Admin` | Admin endpoints, the admin policy, the root-admin bootstrap and the registration gate. |
| `Features/Branches`, `Features/PullRequests` | Branch and pull request endpoints. |
| `Features/Git` | The authenticated `git http-backend` proxy and its Basic-auth handler. |
| `Features/Invites`, `Features/Members`, `Features/Me`, `Features/Workspaces` | Accounts, workspaces and membership. |
| `Features/Mocks` | Hosted mock servers. |
| `Features/Monitors` | Monitor endpoints and the monitor scheduler (a hosted service). |
| `Features/Realtime` | The SignalR `WorkspaceHub`. |
| `Common/` | Endpoint discovery, storage options, workspace mirrors (working copies used by mocks and monitors). |
| `Data/` | `AppDbContext` (EF Core, PostgreSQL) and migrations, applied on startup. |

Authentication uses ASP.NET Core Identity bearer tokens (`MapIdentityApi` under `/auth`). The server's own documentation is in [Server](../server/index.md) and its endpoints in the [REST API](../server/rest-api.md).
