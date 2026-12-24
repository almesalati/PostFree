# Testing

All tests use xUnit v3 on Microsoft.Testing.Platform (`global.json` selects it as the `dotnet test` runner). Each test project is an executable.

## Running tests

```shell
dotnet test --project tests/PostFree.Core.Tests
dotnet test --project tests/PostFree.Avalonia.Tests
dotnet test --project tests/PostFree.Server.Tests
```

Narrow a run to a class or a method; both accept `*` wildcards:

```shell
dotnet test --project tests/PostFree.Core.Tests --filter-class "*StorageTests"
dotnet test --project tests/PostFree.Core.Tests --filter-method "*On_disk_json_is_pinned*"
```

## Test projects

| Project | Tests | Needs |
| --- | --- | --- |
| `tests/PostFree.Core.Tests` | `PostFree.Core` | Nothing beyond the SDK. |
| `tests/PostFree.Avalonia.Tests` | The desktop app: view-models, views, windows, on the Avalonia headless platform | Nothing beyond the SDK; the collaboration tests also use a running server stack. |
| `tests/PostFree.Server.Tests` | The server, end to end over real HTTP, git and SignalR | Docker, and `git` on `PATH`. |

`tests/PostFree.Desktop.Tests` is not in `PostFree.slnx`; it belongs to the retired reference code in `src/PostFree.Desktop`.

### PostFree.Core.Tests

One test class per feature area, for example:

| Class | Covers |
| --- | --- |
| `StorageTests` | `WorkspaceStore`: tree round trip with rename and move, the pinned on-disk format, atomic and skipped writes, corrupt files, variable scopes. |
| `GitTests`, `LocalPullRequestsTests` | `GitSync` and local pull requests. |
| `HttpEngineTests`, `HttpOptionsTests`, `KeyValueEnabledTests`, `InterpolationTests`, `PromptTests`, `FakeDataTests` | Sending, options, enabled rows, `{{variable}}` resolution, prompts, dynamic variables. |
| `ScriptingTests`, `ScriptStepsTests`, `ScriptCompletionsTests` | The `pf.*` script engine, script steps and their storage, completions. |
| `GrpcTests`, `GrpcTemplateTests` | Dynamic gRPC against an in-process gRPC server (Kestrel on a loopback port, with reflection), message templates. |
| `ImportTests`, `CurlConverterTests`, `InsomniaImportTests`, `OpenApiImportTests` | Importers. |
| `MockTests`, `CodeGeneratorTests`, `JsonToolsTests`, `TextTests`, `TextDiffTests`, `RequestDiffTests` | Mocks, code snippets, JSON filtering, text tools and diffs. |
| `SecretProtectorTests` | Secret encryption. The DPAPI test is skipped off Windows and the keyring test is skipped on Windows; with no keyring available, the keyring test only checks that the secret is refused. |
| `WorkspaceLockTests` | The one-window-per-workspace lock. |

### PostFree.Avalonia.Tests

These tests run the real `App` (themes and resources included) on Avalonia's headless platform, rendering through Skia, so they need no display.

- `Sta.Run(async () => ...)` runs a test body on the UI thread of the headless app, with a fresh app and dispatcher per test. `Sta.Idle()` lets queued dispatcher work (bindings, layout, posted continuations) run.
- A module initializer points `POSTFREE_APPDATA` at a throwaway folder under the repo's `artifacts`, so settings, layout and session writes from tests never touch your real app data.
- Tests that share static state (`AppSettings.Current`) are in the same xUnit collection so they don't run in parallel.

`CollaborationTests` drive collaboration end to end through the view-models against the server stack at `http://localhost:8080`, started with `docker compose -f docker/compose.yaml up -d --build` and an admin account. They use `admin@postfree.test` / `Admin-Pass-123!` unless `POSTFREE_TEST_ADMIN_EMAIL` and `POSTFREE_TEST_ADMIN_PASSWORD` are set; set the same values as `Admin__Email` and `Admin__Password` for the server. When no server answers on `/health`, these tests are skipped. They also fail any UI-thread step longer than 50 ms.

### PostFree.Server.Tests

An assembly fixture (`ServerFixture`) starts one PostgreSQL 17 container through Testcontainers and one real Kestrel server on a free port (git clients need a real port), shared by every test. Repositories, keys and mirrors go to a temporary folder. Tests that change server-wide state, such as `AdminTests`, start their own server on their own database.

The server serves git by running `git http-backend`, so `git` must be on `PATH`.

The classes cover the REST API, git push and pull through the proxy, the realtime hub, workspace mirrors, hosted mocks, monitors, branches and pull requests, admin, and a two-client sync scenario (`SyncScenarioTests`).

## The on-disk format test

`StorageTests.On_disk_json_is_pinned_and_uses_lf_line_endings` pins the workspace file format: it writes every file type and compares the bytes with a reference serializer that spells out the format options. If it fails, the bytes PostFree writes for existing workspaces would change, which shows up as a diff in every user's git history. See [Workspace layout](../workspace-format/index.md#the-format-is-pinned-by-a-test).

## Explicit tests (benchmarks)

Benchmarks and UI timing runs are marked `[Fact(Explicit = true)]` and are skipped by a normal run. Run only them with `-- --explicit only`, in Release:

```shell
dotnet test --project tests/PostFree.Core.Tests -c Release -- --explicit only
dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class "*UiPerfTests"
```

| Project | Classes |
| --- | --- |
| `PostFree.Core.Tests` | `PerfTests` |
| `PostFree.Avalonia.Tests` | `UiPerfTests`, `ControlCostTests`, `DiffPerfTests`, `WorkloadPerfTests` |

The screenshots in the README and the docs are explicit tests too. They render the real window headlessly over a demo workspace:

```shell
dotnet test --project tests/PostFree.Avalonia.Tests -- --explicit only --filter-class "*ReadmeScreenshots" --filter-class "*DocsScreenshots"
```

What each benchmark measures and how to read the output is in [Performance](performance.md#benchmarks).

## Conventions

- One focused test file per feature.
- Tests that need a workspace create it in a temporary folder and delete it on dispose.
- UI tests run on the UI thread through `Sta.Run`, the way the view-models expect.
