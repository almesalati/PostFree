# PostFree

Postman-class API client: offline-first cross-platform desktop app (Avalonia) plus an optional collaboration server. A workspace is a git repo of JSON files; the server is an authenticated git remote plus users/workspaces/invites, a realtime hub, hosted mocks and monitors.

## Hard rules
- Desktop work happens only in the Avalonia app (`src/PostFree.Avalonia`). The WPF app (`src/PostFree.Desktop`) is deprecated: no new features, fixes or refactors there, and it no longer has to build. It stays in the repo only as a porting reference, outside `PostFree.slnx`. Its `ViewModels/`, `Shortcuts/` and `AppSettings.cs` are still the shared view-model source that the Avalonia app links. Edit them for Avalonia and ignore WPF compile breaks.
- No mention of any AI tool or coding agent in anything the project ships or publishes: code, code comments, XAML, docs, Docker files, commit messages (no `Co-Authored-By` trailers), `CHANGELOG.md`, release notes and release descriptions. Exempt: the agent tooling itself (`CLAUDE.md`, `.claude/`) and the README disclaimer the owner wrote.
- Mark deliberate simplifications with a `// NOTE:` comment naming the limit and the upgrade path.
- Fast and highly optimized, everywhere: performance is a feature requirement, not a later pass. Measure hot paths (`--perf`, benchmarks) before and after a change; prefer allocation-free and incremental work (virtualize, debounce, cache, compute only what's visible); no change may make startup, typing, tab switching, sending or rendering measurably slower.
- Never block the UI thread: file I/O, git, JSON parsing of large data, imports and network work run off the UI thread; only apply results on it (`Dispatcher.InvokeAsync`, never `Invoke`). No single UI-thread step over ~50 ms.
- Core is a library: every `await` uses `ConfigureAwait(false)` (CA2007 is an error in `src/PostFree.Core/.editorconfig`). No `.Result`/`.Wait()` on the UI path.
- Workspace files are the git-diffed contract: write them only through `WorkspaceStore` (System.Text.Json source-gen context, LF line endings, atomic temp+rename writes, unchanged bytes skipped). The on-disk format is pinned by a test.
- Secrets, cookies, drafts, response history and other local state live only in `<workspace>/.postfree/` (gitignored) or `ApplicationData/PostFree.Avalonia/`. Never commit them; never send secrets to the server.
- In dev (run from the repo) never use OS special folders for local data: it goes in the git-ignored `artifacts/` folder at the repo root (`DevPaths.Artifacts`; app data in `artifacts/appdata`). Published builds use `ApplicationData/PostFree.Avalonia/`. Reading the user's own files (`~/.ssh`) and locating system tools are not local data.
- Git repos (client and server) use branch `main`.
- Commit only when asked; plain descriptive commit messages.
- Every user-visible change adds a line under `## [Unreleased]` in `CHANGELOG.md` (Keep a Changelog: Added / Changed / Fixed / Removed); a release renames that section to the version.

## Layout
- `src/PostFree.Core` (net10.0, UI-free, shared with the server): `Model/` (on-disk contract), `Storage/` (`WorkspaceStore`, `ResponseHistory`), `Http/` (HttpEngine, VariableContext, auth, cookies, LocalState, WebSocket), `Scripting/` (Jint `pf.*`, request/collection/monitor runners), `Grpc/` (dynamic gRPC), `Git/` (LibGit2Sharp `GitSync`, all git calls live here), `Import/` (Postman, cURL), `Mocks/`, `Text/` (JSONPath filter, fuzzy match, bulk edit), `Server/` (DTOs, `PostFreeClient`, `RealtimeClient`).
- `src/PostFree.Avalonia` (net10.0, Windows/macOS/Linux): Avalonia 12 + FluentAvaloniaUI + FluentIcons + AvaloniaEdit + Dock.Avalonia + CommunityToolkit.Mvvm, MVVM. Plan and status: `docs/avalonia-app.md`.
  - `Ui.cs` is the only UI-framework seam the view-models call (dispatcher, clipboard, dialogs, pickers, windows).
  - `Views/` (namespace `PostFree.Desktop.Views`), `Converters/`, compiled bindings (`x:DataType`) everywhere.
- `src/PostFree.Desktop` (deprecated WPF app, reference only). Its shared parts, linked into the Avalonia app:
  - `WorkspaceViewModel*` partials are the single mutation funnel for a workspace (Id indexes, `ApplyRemoteChange/Delete/Move`, session drafts, sync, auto-commit via `Changed()`).
  - `Shortcuts/` is the shortcut registry shown in the cheat sheet; register every new shortcut there.
- Avalonia `Themes/` holds the design system (tokens, light/dark `ThemeDictionaries`, density, the control-theme catalogue at the top of `Controls.axaml`). Use these keys and themes (`Theme="{StaticResource HintTextTheme}"`), not new class styles: a style ending in a class is attached to every control of its type; don't hardcode colors or sizes.
- Avalonia `Perf.cs`: `--perf` timing log and UI-stall watchdog (`ApplicationData/PostFree.Avalonia/perf.log`).
- `src/PostFree.Server`: ASP.NET Core minimal APIs (vertical slices under `Features/`), ASP.NET Core Identity bearer tokens, EF Core + PostgreSQL, `git http-backend` proxy, SignalR hub, workspace mirrors, hosted mocks, monitor scheduler. Runs in Docker (`docker/`).
- `tests/*`: xUnit v3 on Microsoft.Testing.Platform.

## Commands
- Build: `dotnet build PostFree.slnx` (warnings are errors)
- Tests: `dotnet test --project tests/PostFree.Core.Tests` (also `PostFree.Server.Tests` — needs Docker for Testcontainers — and `PostFree.Avalonia.Tests`). Narrow with `--filter-class` / `--filter-method`.
- Benchmarks: `dotnet test --project tests/PostFree.Core.Tests -c Release -- --explicit only`
- Server stack: `docker compose -f docker/compose.yaml up -d --build` (tear down with `down -v`).
- Run the app: `dotnet run --project src/PostFree.Avalonia` (timing: add `--perf`).
- Publish: `dotnet publish src/PostFree.Avalonia -c Release -r <rid>` gives one self-contained single-file executable; packages via `installer/build.ps1`, `packaging/linux/build-appimage.sh`, `packaging/macos/build-app.sh`.
- CI (`.github/workflows`): `build.yml` builds only the projects a change affects (`dotnet affected`, no tests) on every push to main and pull request; `release.yml` packages win-x64, linux-x64 and osx-arm64 when a GitHub Release is published and attaches them to it (a release published without notes gets its `CHANGELOG.md` section plus `.github/release-notes.md`); a manual run only builds.
- Plugin packages (contract, `postfree-plugin` tool, template): `packages.yml` publishes them to GitHub Packages when a release is published or by a manual run. They share `PluginSdkVersion` in `Directory.Build.props`; raise it with any change to them or to `src/PostFree.Core/Plugins`, because a published version is skipped.
- Docs: `dotnet tool restore && dotnet docfx docs/site/docfx.json` (docfx site in `docs/site/`, output `artifacts/docs/`, must build with 0 warnings); preview with `dotnet docfx docs/site/docfx.json --serve`. `.github/workflows/docs.yml` publishes it to https://almesalati.github.io/PostFree/ on pushes to main that touch the docs or Core.

## Conventions
- Central package versions in `Directory.Packages.props` (no `Version` in csproj). After adding, removing or upgrading a package, run `pwsh packaging/third-party-notices.ps1` and commit the regenerated `THIRD-PARTY-NOTICES.txt` (embedded in the app, shipped in every package).
- Prefer the standard library and already-referenced packages; minimal code; one focused test file per feature.
- Modern C# (primary constructors, collection expressions, records, file-scoped namespaces).
