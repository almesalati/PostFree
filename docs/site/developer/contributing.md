# Contributing

This page collects the rules every change follows. Read [Architecture](index.md) first for where things live.

## Hard rules

| Rule | What it means |
| --- | --- |
| Desktop work happens in the Avalonia app | UI code goes in `src/PostFree.Avalonia`. Its view-models, shortcut registry and `AppSettings.cs` are the linked files in `src/PostFree.Desktop/ViewModels`, `src/PostFree.Desktop/Shortcuts` and `src/PostFree.Desktop/AppSettings.cs`; edit them there. Leave the rest of `src/PostFree.Desktop` alone: it is a retired reference outside the solution, and it does not have to build. |
| Performance is a requirement | Measure hot paths before and after a change (`--perf`, benchmarks). No change may make startup, typing, tab switching, sending or rendering measurably slower. See [Performance](performance.md). |
| Never block the UI thread | File I/O, git, large JSON parsing, imports and network work run off the UI thread; results are applied with `Dispatcher.InvokeAsync` (via `Ui.InvokeAsync`), never `Invoke`. No UI-thread step over about 50 ms. No `.Result` or `.Wait()` on the UI path. |
| Core is a library | Every `await` in `src/PostFree.Core` uses `ConfigureAwait(false)`; `CA2007` is an error there. Core has no UI dependency. |
| Workspace files go through `WorkspaceStore` | Never write collection, request, environment, monitor or `workspace.json` files any other way. The store guarantees the source-generated JSON, LF line endings, atomic writes and the unchanged-bytes skip. The format is pinned by a test; see [Workspace layout](../workspace-format/index.md). |
| Local state stays local | Secrets, cookies, drafts, response history and other per-machine state live only in `<workspace>/.postfree/` or the app data folder. Never commit them, and never send secrets to the server. See [Local state](../workspace-format/local-state.md). |
| Branch `main` | The repository's main branch is `main`, and so is the branch of every git repository PostFree creates, on the client and on the server. |
| Mark simplifications | A deliberate simplification gets a `// NOTE:` comment that names the limit and the upgrade path. |

An example `NOTE:` from the code:

```csharp
// NOTE: one lock for every workspace in the process; per-folder locks if many workspaces ever write pull requests at once.
static readonly Lock Gate = new();
```

## Code style

- Modern C#: primary constructors, collection expressions, records, file-scoped namespaces.
- Nullable reference types and implicit usings are on everywhere (`Directory.Build.props`), and warnings are errors.
- Prefer the standard library and packages the solution already references. Keep code minimal.
- Package versions live only in `Directory.Packages.props`; a `<PackageReference>` in a project file has no `Version`.
- Workspace mutations in the app go through `WorkspaceViewModel` (local edits through `Committed`, remote ones through `ApplyRemoteChange` / `ApplyRemoteDelete` / `ApplyRemoteMove`), so the Id indexes, the tree, open tabs, auto-commit and realtime stay in step.
- View-models reach the UI framework only through `Ui` (`src/PostFree.Avalonia/Ui.cs`): dispatcher, clipboard, dialogs, pickers, windows.
- XAML uses compiled bindings: set `x:DataType` on every view and template.
- All git calls go through `GitSync` in `PostFree.Core.Git`.

## Design system

The app's look is defined in `src/PostFree.Avalonia/Themes`. Use its keys and classes; don't hardcode colors or sizes.

| File | Contents |
| --- | --- |
| `Tokens.axaml` | Spacing, gap and radius tokens (spacing scale 4 / 8 / 12 / 16 / 24; radius 4 and 8). |
| `Colors.axaml` | The app palette as light and dark theme dictionaries (Avalonia picks the one for the active theme variant), and elevation shadows. Every text color is at least 4.5:1 contrast on its theme's surfaces. |
| `Density.Compact.axaml`, `Density.Comfortable.axaml` | Control, row and text sizes for the two densities (same keys in both). A new density key goes into both files and into the density section of `Controls.axaml`, which re-binds it dynamically so the switch is live. |
| `Controls.axaml` | Shared styles. The style-class catalogue at the top lists every class (text, icons, buttons, inputs, lists, badges, surfaces) and when to use it. |

Run the app with `--theme-gallery` to see every style class in light and dark, with the density switched live (see [Building](building.md#run-the-desktop-app)).

## Keyboard shortcuts

Every shortcut is registered in the shortcut registry in `src/PostFree.Desktop/Shortcuts`: one `Shortcut(DefaultKeys, Action, Area)` field in the partial file for its area (`Shortcuts.Global.cs`, `Shortcuts.Sidebar.cs`, `Shortcuts.Request.cs`, `Shortcuts.Grpc.cs`, `Shortcuts.Response.cs`, `Shortcuts.Drafts.cs`, `Shortcuts.Diff.cs`), added to that area's array. The registry feeds the cheat sheet, tooltips and menus, and Preferences → Keyboard, where users can rebind it. Key text such as `Ctrl+Shift+K` means Cmd instead of Ctrl on macOS.

Shortcuts handled by a control or a key pattern rather than a gesture lookup are marked `Fixed = true`: listed, but not rebindable. Register a new shortcut even then, so it shows up in the cheat sheet. See [Keyboard shortcuts](../user-guide/keyboard-shortcuts.md).

## Tests

- One focused test file per feature, in the test project of the code it covers.
- Run the tests for what you changed; see [Testing](testing.md).
- A change that touches a hot path comes with before and after numbers from `--perf` or the benchmarks.

## Changelog

`CHANGELOG.md` follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Every change a user would notice adds a line under `## [Unreleased]`, in the Added, Changed, Fixed or Removed group. A release renames that section to the version (see [Releasing](packaging.md#releasing)).

## Dependencies and notices

Prefer the standard library and packages the solution already references. After adding, removing or upgrading a package, regenerate the third-party notices and commit the result:

```shell
pwsh packaging/third-party-notices.ps1
```

The script builds the desktop app and the server in Release, reads the packages each ships from its `.deps.json`, and writes `THIRD-PARTY-NOTICES.txt` with every component's copyright and license. See [Third-party notices](packaging.md#third-party-notices).

## Commits

Commit messages are plain and descriptive: say what changed and why, in ordinary sentences.

## License

PostFree is MIT-licensed (`LICENSE`), and contributions are accepted under the same license.
