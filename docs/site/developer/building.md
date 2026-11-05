# Building and running

## Prerequisites

| Tool | Needed for |
| --- | --- |
| .NET 10 SDK | Everything. All projects target `net10.0`. `global.json` does not pin an SDK version; it only selects the Microsoft.Testing.Platform test runner. |
| git | Cloning the repository, and running the server outside Docker (it starts `git http-backend`; the executable is `git` from `PATH` unless `Git:Executable` is set). |
| Docker | The server stack (`docker/compose.yaml`) and the server tests (Testcontainers). |

The installer and the macOS and Linux packages need more tools; see [Packaging](packaging.md).

## Build

```shell
dotnet build PostFree.slnx
```

`PostFree.slnx` contains the app, Core, the server and their three test projects. Settings that apply to every project are in `Directory.Build.props`:

| Setting | Value |
| --- | --- |
| `TargetFramework` | `net10.0` |
| `Nullable` | `enable` |
| `ImplicitUsings` | `enable` |
| `TreatWarningsAsErrors` | `true`: any compiler or analyzer warning fails the build. |

Package versions are managed centrally in `Directory.Packages.props` (`ManagePackageVersionsCentrally`). Project files list `<PackageReference Include="..." />` without a `Version`; to add or update a package, change its `<PackageVersion>` in `Directory.Packages.props`.

`src/PostFree.Core/.editorconfig` makes `CA2007` (missing `ConfigureAwait`) an error in Core; see [Architecture](index.md).

## Run the desktop app

```shell
dotnet run --project src/PostFree.Avalonia
```

The project builds `PostFree.exe` (`PostFree` on macOS and Linux). Command-line flags:

| Flag | Effect |
| --- | --- |
| `--perf` | Writes startup and operation timings, and UI-thread stalls, to `perf.log` in the app data folder. See [Performance](performance.md). |
| `--perf-auto` | Like `--perf`, and opens the workspace without restoring its session. No automated scenario runs in this build: it logs that and closes the window once the workspace is interactive. |
| `--no-plugins` | Safe mode: lists installed plugins and activates none of them for this run. See [Plugins](../user-guide/plugins.md#safe-mode). |
| `--plugin-dev <folder>` | Loads a plugin from its build folder for this run, through a copy, with no install prompt. Repeatable. `--no-plugins` wins over it. Never saved. See [Writing plugins](writing-plugins.md#run-it-from-its-build-folder). |
| `--theme-gallery [folder]` | Development aid: instead of the app, shows a window with every style class in light and dark, with density switched live. With a folder, it saves screenshots there (`gallery-<density>-<page>.png`) and exits. |

Environment variables:

| Variable | Effect |
| --- | --- |
| `POSTFREE_APPDATA` | Replaces the app data folder (settings, dock layout, server sign-in, perf log). Useful for side-by-side runs that must not touch your real settings. |
| `POSTFREE_PERF_LOG` | Writes the perf log to this file instead, so concurrent measurement runs don't interleave. |

A build run from the repo keeps its local data in the git-ignored `artifacts` folder at the repo root, not in your user folders: settings, dock layout, server sign-in and perf log in `artifacts/appdata`, new local copies of server workspaces in `artifacts/workspaces`. It never touches an installed app's data. `POSTFREE_APPDATA` still takes precedence. A publish (`dotnet publish -r <rid>`) uses the user folders, wherever it runs.

A Release publish (`dotnet publish -c Release -r <rid>`) compiles ReadyToRun code, so the window shows faster at the cost of a larger download. Debug builds and plain `dotnet build` are not affected.

## Run the server stack

```shell
docker compose -f docker/compose.yaml up -d --build
```

This builds the server image from `docker/Dockerfile` and starts it with PostgreSQL 17. The server listens on `http://localhost:8080`; `GET /health` reports readiness. Data lives in the named volumes `pgdata`, `repos`, `keys` and `mirrors`.

To create a root admin on first start, set `Admin__Email` and `Admin__Password` for the `server` service (they are commented out in `compose.yaml`). See [Deploying the server](../server/deploy.md) for every setting.

Stop it, deleting all its data:

```shell
docker compose -f docker/compose.yaml down -v
```

Without `-v` the volumes, and so the accounts and workspaces, are kept.

### Running the server from source

`dotnet run --project src/PostFree.Server` uses `appsettings.Development.json`:

- PostgreSQL at `localhost:5432`, database, user and password `postfree`. The compose file does not publish the database port, so this needs a PostgreSQL you expose yourself.
- Repositories, keys and mirrors under `docker/data/` (gitignored).
- `https://localhost:30938` and `http://localhost:30939` (from `Properties/launchSettings.json`).
- The OpenAPI document is mapped in Development only.

Migrations are applied automatically on startup.

## Build the documentation

The documentation site is built with docfx, a local .NET tool pinned in `.config/dotnet-tools.json`.

```shell
dotnet tool restore
dotnet docfx docs/site/docfx.json
```

This generates the API reference from `src/PostFree.Core/PostFree.Core.csproj` into `docs/site/api/` (the generated `.yml` files are gitignored) and builds the site into `artifacts/docs/`.

To preview it in a browser:

```shell
dotnet docfx docs/site/docfx.json --serve
```

> [!TIP]
> `docfx --serve` uses port 8080 by default, the same as the server stack. Add `--port 8081` (or any free port) when both run.
