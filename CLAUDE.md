# PostFree

Postman-class API client: offline-first WPF desktop app plus an optional collaboration server. A workspace is a git repo of JSON files; the server is an authenticated git remote plus users/workspaces/invites, a realtime hub, hosted mocks and monitors.

## Hard rules
- No mention of any AI tool or coding agent anywhere in the repo: commit messages (no `Co-Authored-By` trailers), code comments, XAML, docs, Docker files.
- Mark deliberate simplifications with a `// NOTE:` comment naming the limit and the upgrade path.
- Never block the UI thread: file I/O, git, JSON parsing of large data, imports and network work run off the UI thread; only apply results on it (`Dispatcher.InvokeAsync`, never `Invoke`). No single UI-thread step over ~50 ms.
- Core is a library: every `await` uses `ConfigureAwait(false)` (CA2007 is an error in `src/PostFree.Core/.editorconfig`). No `.Result`/`.Wait()` on the UI path.
- Workspace files are the git-diffed contract: write them only through `WorkspaceStore` (System.Text.Json source-gen context, LF line endings, atomic temp+rename writes, unchanged bytes skipped). The on-disk format is pinned by a test.
- Secrets, cookies, drafts, response history and other local state live only in `<workspace>/.postfree/` (gitignored) or `%AppData%/PostFree/`. Never commit them; never send secrets to the server.
- Git repos (client and server) use branch `main`.
- Commit only when asked; plain descriptive commit messages.

## Layout
- `src/PostFree.Core` (net10.0, UI-free, shared with the server): `Model/` (on-disk contract), `Storage/` (`WorkspaceStore`, `ResponseHistory`), `Http/` (HttpEngine, VariableContext, auth, cookies, LocalState, WebSocket), `Scripting/` (Jint `pm.*`, request/collection/monitor runners), `Grpc/` (dynamic gRPC), `Git/` (LibGit2Sharp `GitSync`, all git calls live here), `Import/` (Postman, cURL), `Mocks/`, `Text/` (JSONPath filter, fuzzy match, bulk edit), `Server/` (DTOs, `PostFreeClient`, `RealtimeClient`).
- `src/PostFree.Desktop` (net10.0-windows): WPF + WPF-UI (Fluent) + CommunityToolkit.Mvvm + AvalonEdit + AvalonDock, MVVM.
  - `WorkspaceViewModel*` partials are the single mutation funnel for a workspace (Id indexes, `ApplyRemoteChange/Delete/Move`, session drafts, sync, auto-commit via `Changed()`).
  - `Themes/` holds the design system (tokens, light/dark palettes, density, shared styles such as `MethodBadge`, `IconButton`, text styles). Use these keys; don't hardcode colors or sizes.
  - `Shortcuts/` is the shortcut registry shown in the cheat sheet; register every new shortcut there.
  - `Perf.cs`: `--perf` timing log and UI-stall watchdog (`%AppData%/PostFree/perf.log`).
- `src/PostFree.Server`: ASP.NET Core minimal APIs (vertical slices under `Features/`), ASP.NET Core Identity bearer tokens, EF Core + PostgreSQL, `git http-backend` proxy, SignalR hub, workspace mirrors, hosted mocks, monitor scheduler. Runs in Docker (`docker/`).
- `tests/*`: xUnit v3 on Microsoft.Testing.Platform.

## Commands
- Build: `dotnet build PostFree.slnx` (warnings are errors)
- Tests: `dotnet test --project tests/PostFree.Core.Tests` (also `PostFree.Server.Tests` — needs Docker for Testcontainers — and `PostFree.Desktop.Tests`). Narrow with `--filter-class` / `--filter-method`.
- Benchmarks: `dotnet test --project tests/PostFree.Core.Tests -c Release -- --explicit only`
- Server stack: `docker compose -f docker/compose.yaml up -d --build` (tear down with `down -v`).
- Desktop timing: run `PostFree.Desktop.exe --perf`.

## Conventions
- Central package versions in `Directory.Packages.props` (no `Version` in csproj).
- Prefer the standard library and already-referenced packages; minimal code; one focused test file per feature.
- Modern C# (primary constructors, collection expressions, records, file-scoped namespaces).
