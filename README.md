<div align="center">

<img src="art/png/postfree-256.png" alt="PostFree" width="128" height="128" />

# PostFree

**A fast, offline-first API client for Windows, macOS and Linux, with an optional self-hosted collaboration server.**

Your workspace is a plain git repo of JSON files. No account, no cloud, no lock-in.

![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Desktop](https://img.shields.io/badge/desktop-Avalonia%20(Windows%20%C2%B7%20macOS%20%C2%B7%20Linux)-8B44AC)
![Server](https://img.shields.io/badge/server-ASP.NET%20Core%20%2B%20PostgreSQL-336791?logo=postgresql&logoColor=white)
![Docker](https://img.shields.io/badge/deploy-Docker-2496ED?logo=docker&logoColor=white)
![Tests](https://img.shields.io/badge/tests-xUnit%20v3-5E2A84)

[Features](#features) · [Quick start](#quick-start) · [Workspaces on disk](#workspaces-on-disk) · [Collaboration server](#collaboration-server) · [Shortcuts](#keyboard-shortcuts) · [Development](#development) · [License](#license) · [Support](#support)

<br />

<img src="docs/images/request-dark.png" alt="A POST request with its JSON body and the pretty-printed response, dark theme" width="900" />

</div>

> [!WARNING]
> **Disclaimer:** PostFree is a vibe-coded project. It is not professional software and was not built with professional engineering practices. Honestly, I'm ashamed of making it this way: I just vibe coded it. Use it at your own risk and don't rely on it for anything important.

| | | |
|---|---|---|
| <img src="docs/images/request-light.png" alt="The same request in the light theme" /> | <img src="docs/images/home-light.png" alt="Workspace home: every collection with its request and folder counts" /> | <img src="docs/images/params-dark.png" alt="A GET request with query params and an account response" /> |
| Light theme | Workspace home | Query params and response |

---

## Why PostFree

- **Offline first.** Everything works with no network and no sign-in. The server is optional.
- **Git is the database.** Collections, environments and monitors are one JSON file per item, written with stable bytes and LF line endings, so diffs and code review just work.
- **Secrets stay local.** Current values, cookies, drafts and response history live in a gitignored `.postfree/` folder. Secret values and fetched OAuth 2.0 tokens are protected with the OS keyring (DPAPI on Windows, Keychain on macOS, libsecret on Linux) and are never sent to the server.
- **Fast.** No UI-thread step over ~50 ms: file I/O, git, imports, parsing and network all run in the background. Run with `--perf` to see the timings yourself.
- **Postman-compatible.** Import and export Postman Collection v2.1 and environments, paste cURL; imported scripts move to the `pf.*` scripting API automatically.

## Features

### Requests

| | |
|---|---|
| **Protocols** | HTTP, GraphQL, WebSocket, gRPC (dynamic, via server reflection or `.proto`) |
| **Bodies** | None, raw text, JSON, `x-www-form-urlencoded`, multipart form data, binary file, GraphQL query + variables |
| **Auth** | Inherit from parent, None, Basic, Bearer, API key (header or query), Digest, NTLM, OAuth 2.0 |
| **Variables** | `{{var}}` from globals, collection variables, environments and iteration data, with live resolution in the URL box |
| **Cookies** | Per-workspace cookie jar with a cookie manager |
| **Code snippets** | cURL, C# `HttpClient`, JavaScript `fetch`, Python `requests`, HTTPie, generated from exactly what the engine would send |
| **Examples** | Saved response examples per request, which also drive mock servers |

### Responses

- Pretty, Raw, Tree and Preview views with code folding and find.
- **JSONPath filter** over the response body.
- **Response history** per request, with side-by-side **compare** of any two responses.
- Timing, size, headers, cookies and test results at a glance.

### Scripting and testing

Pre-request and test scripts run in an embedded JavaScript engine (Jint) with the `pf` API:

```js
pf.test("returns the created user", () => {
  pf.expect(pf.response.code).to.equal(201);
  const user = pf.response.json();
  pf.expect(user).to.have.property("id");
  pf.environment.set("userId", user.id);
});
```

- `pf.environment`, `pf.collectionVariables`, `pf.globals`, `pf.variables`, `pf.iterationData`
- `pf.test` / `pf.expect` assertions, `pf.request`, `pf.response`, `pf.sendRequest`
- `setNextRequest` for flow control in the collection runner, plus `console.*`, `btoa` / `atob`

### Collections, runner, mocks and monitors

- **Collection runner** with iterations, data files and flow control, showing pass/fail per request.
- **Local mock server** that answers from a collection's saved examples, matching on method, path (`:id` and `{{var}}` segments) and headers.
- **Monitors**: schedule a collection to run periodically, locally while the app is open, or on the server.
- **Import / export**: Postman Collection v2.1, Postman environments, cURL.

### The workspace UI

- Dockable, floatable panes (Dock.Avalonia), tabs with most-recently-used switching and reopen-closed-tab.
- **Workspace home** (`Alt+Home`): every collection with its counts; click one to show it in the sidebar.
- **Quick open** (`Ctrl+P`), **command palette** (`Ctrl+Shift+P`) and a built-in shortcut cheat sheet (`F1`).
- Session **drafts**: unsaved edits survive restarts, with an "unsaved changes" overview.
- Fluent design (FluentAvaloniaUI) with light and dark themes, comfortable and compact density, zoom, and bundled JetBrains Mono.
- **Git built in**: history, diffs, blame, branches, merge and pull requests. Changes commit automatically, or turn that off in Preferences and commit yourself from *Uncommitted changes*.
- Response below or beside the request (`Ctrl+Alt+L`).

### Collaboration (with the server)

- Sign in, create shared workspaces and invite people by code with **Viewer / Editor / Owner** roles.
- Sync is plain git push/pull against the server, with a conflict-resolution dialog when edits collide.
- **Realtime presence** and live updates over SignalR: see who is in the workspace and get their changes as they save.
- **Hosted mocks** and **server-side monitors** that keep running when nobody has the app open.

## Quick start

### Install the desktop app

Build the installer (needs [Inno Setup 6](https://jrsoftware.org/isinfo.php), `winget install JRSoftware.InnoSetup`):

```powershell
pwsh installer/build.ps1 -Version 1.0.0
# → artifacts/installer/PostFree-1.0.0.0-win-x64-setup.exe
```

macOS (`.app` + `.dmg`) and Linux (AppImage + tarball) packages come from `packaging/macos/build-app.sh` and `packaging/linux/build-appimage.sh`.

Or run it straight from source:

```powershell
dotnet run --project src/PostFree.Avalonia
```

Then create a workspace in any folder, or import a Postman collection from the welcome screen.

### Run the collaboration server

```powershell
docker compose -f docker/compose.yaml up -d --build
```

This starts PostgreSQL 17 and the server on `http://localhost:8080`. Check it with `GET /health`. Sign in from the desktop app and point it at that URL.

> [!IMPORTANT]
> For anything beyond localhost, put a TLS-terminating reverse proxy in front of the server and have it send `X-Forwarded-*` headers. Set `POSTGRES_PASSWORD` instead of using the default.

Tear down (including data) with `docker compose -f docker/compose.yaml down -v`.

## Workspaces on disk

A workspace is a folder you can `git init`, commit and push anywhere. Folder and file names are for humans; identity is the `id` inside each file, so renames and moves diff cleanly.

```text
my-workspace/
├── workspace.json
├── .gitignore                       # ignores .postfree/
├── collections/
│   └── Billing API/
│       ├── folder.json              # collection settings, auth, scripts, variables
│       ├── Create invoice.req.json
│       └── Customers/
│           ├── folder.json
│           └── Get customer.req.json
├── environments/
│   ├── Local.env.json               # variable names and shared initial values
│   └── Staging.env.json
├── monitors/
│   └── Nightly smoke.monitor.json
└── .postfree/                       # local only, never committed
    ├── state.json                   # active environment, current values, OAuth 2.0 tokens (secrets keyring-protected)
    └── ...                          # cookies, drafts, response history, monitor runs
```

Writes are atomic (temp file + rename), unchanged files are never rewritten, and the format is pinned by a test, so upgrading PostFree won't churn your repo.

App-wide settings live in `%AppData%/PostFree.Avalonia/` (the folder name predates the rename and is kept so settings carry over).

## Collaboration server

ASP.NET Core minimal APIs with ASP.NET Core Identity bearer tokens, EF Core on PostgreSQL, and `git http-backend` for the repos.

| Area | Endpoints |
|---|---|
| Auth | `/auth/register`, `/auth/login`, `/auth/refresh`, … (ASP.NET Core Identity) |
| Me | `GET` / `PATCH /me` |
| Workspaces | `GET` / `POST /workspaces`, `GET` / `PATCH` / `DELETE /workspaces/{id}` |
| Members | `GET /workspaces/{id}/members`, `PUT` / `DELETE /workspaces/{id}/members/{userId}` |
| Invites | `GET` / `POST /workspaces/{id}/invites`, `DELETE …/invites/{code}`, `POST /invites/{code}/redeem` |
| Git remote | `/git/{workspaceId}.git/…` (smart HTTP: clone, fetch, push) |
| Realtime | SignalR hub at `/hubs/workspace` (presence and live item changes) |
| Mocks | `GET` / `PUT /workspaces/{id}/mocks/{collectionId}`, served at `/mock/{workspaceId}/{collectionId}/…` |
| Monitors | `GET /workspaces/{id}/monitors/runs`, `POST /workspaces/{id}/monitors/{monitorId}/run` |
| Admin | `/admin/stats`, `/admin/users[/{id}[/password]]`, `/admin/workspaces[/{id}[/members[/{userId}]]]`, `/admin/settings` (Admin role only) |
| Health | `GET /health` |

The OpenAPI document is available in the Development environment.

**Configuration** (`appsettings.json` or environment variables):

| Key | Default | Purpose |
|---|---|---|
| `ConnectionStrings__Postgres` | | PostgreSQL connection string |
| `Storage__ReposPath` | `/data/repos` | Bare git repos, one per workspace |
| `Storage__KeysPath` | `/data/keys` | Data Protection key ring (keeps tokens valid across restarts) |
| `Storage__MirrorsPath` | `/data/mirrors` | Working copies for hosted mocks and monitors (rebuilt if lost) |
| `Git__Executable` | `git` | Path to the `git` binary |
| `Admin__Email` | | Root admin account, provisioned on startup |
| `Admin__Password` | | Its password when it is created (Identity password rules apply; never logged) |
| `Admin__ResetPassword` | `false` | Lockout recovery: force-set the admin password from `Admin__Password` on startup |

**Administration.** Set `Admin__Email` and `Admin__Password` (see the commented lines in `docker/compose.yaml`) and the server creates that account on startup and puts it in the Admin role. Restarts are idempotent: an existing account keeps its password and only gets the role. Admins manage users (create, disable, reset passwords, promote), workspaces and their members, and the registration mode. A server first started with an admin configured allows sign-up only through an admin (`AdminOnly`); one started without stays `Open`, as before. Disabled accounts are locked out of login, token refresh, the API, git and the realtime hub within seconds.

## Architecture

```mermaid
flowchart LR
    subgraph Desktop["PostFree.Avalonia (Windows · macOS · Linux)"]
        UI[Views + ViewModels]
    end
    subgraph Core["PostFree.Core (net10.0, UI-free)"]
        Store[WorkspaceStore]
        Http[HttpEngine · WebSocket · gRPC]
        Script[Jint scripting · runners]
        Git[GitSync · LibGit2Sharp]
        Client[PostFreeClient · RealtimeClient]
    end
    subgraph Server["PostFree.Server (ASP.NET Core)"]
        API[Minimal APIs]
        Hub[SignalR hub]
        GitHttp[git http-backend]
        Jobs[Hosted mocks · monitors]
    end
    Disk[(Workspace folder<br/>JSON + git)]
    PG[(PostgreSQL)]
    Repos[(Bare repos)]

    UI --> Store & Http & Script & Git & Client
    Store <--> Disk
    Git <--> Disk
    Git <-- push / pull --> GitHttp
    Client <--> API & Hub
    API --> PG
    GitHttp --> Repos
    Jobs --> Core
```

`PostFree.Core` is shared by the desktop app and the server, so the server's mocks and monitors run the same matcher, HTTP engine and scripts as the desktop.

## Keyboard shortcuts

Press `F1` or `Ctrl+/` in the app for the full list. The essentials:

| Shortcut | Action |
|---|---|
| `Ctrl+Enter` | Send request / connect / invoke |
| `Ctrl+N` / `Ctrl+Shift+N` | New request / new collection |
| `Ctrl+S` / `Ctrl+Alt+S` | Save / save all unsaved tabs |
| `Ctrl+P` | Quick open request |
| `Ctrl+Shift+P` | Command palette |
| `Ctrl+E` | Switch environment |
| `Ctrl+L` | Focus the URL |
| `Ctrl+W` / `Ctrl+Shift+T` | Close tab / reopen closed tab |
| `Ctrl+Tab` | Next tab (most recently used) |
| `Ctrl+B` | Show / hide sidebar |
| `Ctrl+Shift+S` | Sync workspace |
| `Ctrl+Shift+C` | Copy request as cURL |
| `Ctrl+Alt+C` | Show / hide code snippets |
| `Ctrl+Alt+F` | Beautify JSON body |
| `Ctrl+Shift+H` | Response history |
| `Esc` | Cancel the running request |

## Development

**Requirements:** .NET 10 SDK, Docker for the server stack and server tests. The installer needs Windows and Inno Setup; the macOS package needs Xcode command-line tools.

```powershell
# Build everything (warnings are errors)
dotnet build PostFree.slnx

# Tests (xUnit v3 on Microsoft.Testing.Platform)
dotnet test --project tests/PostFree.Core.Tests
dotnet test --project tests/PostFree.Avalonia.Tests      # headless UI tests
dotnet test --project tests/PostFree.Server.Tests        # needs Docker (Testcontainers)

# Narrow a run
dotnet test --project tests/PostFree.Core.Tests --filter-class "*StorageTests"

# Benchmarks
dotnet test --project tests/PostFree.Core.Tests -c Release -- --explicit only

# README screenshots (docs/images): the real window rendered headlessly over a demo workspace
dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*ReadmeScreenshots" -- --explicit only

# Docs (docfx site in docs/site, output in artifacts/docs); --serve previews at http://localhost:8080
dotnet tool restore
dotnet docfx docs/site/docfx.json --serve

# Desktop timing log and UI-stall watchdog → %AppData%/PostFree.Avalonia/perf.log
dotnet run --project src/PostFree.Avalonia -- --perf
```

### Repository layout

```text
src/
  PostFree.Core/       Model, Storage, Http, Scripting, Grpc, Git, Import, Mocks, CodeGen, Text, Server client
  PostFree.Avalonia/   Desktop app: Views, Themes (design tokens, palettes, density), Ui seam, perf harness
  PostFree.Desktop/    Retired WPF app; its ViewModels, Shortcuts and AppSettings are the desktop app's linked source
  PostFree.Server/     Minimal API feature slices, EF Core data, SignalR hub, git proxy, monitor scheduler
tests/                 Core, Avalonia (headless UI) and Server test projects
docker/                Dockerfile and compose stack
installer/             Inno Setup script and build script (Windows)
packaging/             macOS and Linux package scripts
art/                   Logo source and rendered PNGs
docs/                  Documentation site (docs/site, docfx) and design notes
```

### Conventions

- Package versions are central in `Directory.Packages.props`.
- `PostFree.Core` is a library: every `await` uses `ConfigureAwait(false)` (enforced as an error).
- Workspace files are written only through `WorkspaceStore`.
- UI work is applied with `Dispatcher.InvokeAsync`; nothing slow runs on the UI thread.
- New shortcuts are registered in `src/PostFree.Desktop/Shortcuts/` so they show up in the cheat sheet and can be rebound in Preferences.
- Deliberate simplifications are marked with a `// NOTE:` comment naming the limit and the upgrade path.

## Documentation

The full guide (every feature, the `pf.*` reference, the workspace file format, server deployment and REST API, and the developer guide) is in `docs/site`. Build and preview it with `dotnet docfx docs/site/docfx.json --serve`.

## License

PostFree (the desktop app, the Core library and the collaboration server) is free and open source under the [MIT License](LICENSE). Bundled third-party components keep their own licenses; see [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

## Support

PostFree is free, and it will stay free. If it saves you time, please consider supporting its development: star the repository, report bugs, share it with others, and if you can, sponsor me. I'm a developer in Libya, where most payment platforms don't work yet, so a sponsor link will appear here as soon as one does.

Copyright (c) 2026 Almesalati.
