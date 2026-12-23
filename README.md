<div align="center">

<img src="art/png/postfree-256.png" alt="PostFree" width="128" height="128" />

# PostFree

**A fast, offline-first API client and backend toolbox for Windows, macOS and Linux, with an optional self-hosted collaboration server.**

Requests, databases, message brokers and servers in one app. Your workspace is a plain git repo of readable files. No account, no cloud, no lock-in.

![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Desktop](https://img.shields.io/badge/desktop-Avalonia%20(Windows%20%C2%B7%20macOS%20%C2%B7%20Linux)-8B44AC)
![Server](https://img.shields.io/badge/server-ASP.NET%20Core%20%2B%20PostgreSQL-336791?logo=postgresql&logoColor=white)
![Docker](https://img.shields.io/badge/deploy-Docker-2496ED?logo=docker&logoColor=white)
![Tests](https://img.shields.io/badge/tests-xUnit%20v3-5E2A84)

[Features](#features) · [Quick start](#quick-start) · [Workspaces on disk](#workspaces-on-disk) · [Collaboration server](#collaboration-server) · [Shortcuts](#keyboard-shortcuts) · [Development](#development) · [Documentation](https://almesalati.github.io/PostFree/) · [License](#license) · [Support](#support)

<br />

<img src="docs/images/request-dark.png" alt="A POST request with its JSON body and the pretty-printed response, dark theme" width="900" />

</div>

> [!WARNING]
> **Disclaimer:** PostFree is a vibe-coded project, made with AI: I used [Claude](https://claude.com/product/claude-code) by Anthropic to write its code, tests and documentation. I designed the architecture and put real work into it. Honestly, I'm ashamed of making it this way: I just vibe coded it. Use it at your own risk and don't rely on it for anything important.

| | | |
|---|---|---|
| <img src="docs/images/request-light.png" alt="The same request in the light theme" /> | <img src="docs/images/home-light.png" alt="Workspace home: every collection with its request and folder counts" /> | <img src="docs/images/params-dark.png" alt="A GET request with query params and an account response" /> |
| Light theme | Workspace home | Query params and response |

---

## Why PostFree

- **Offline first.** Everything works with no network and no sign-in. The server is optional.
- **Git is the database.** Collections, environments, database connections, hosts and the rest are one file per item, written with stable bytes and LF line endings, so diffs and code review just work.
- **Secrets stay local.** Current values, cookies, drafts and response history live in a gitignored `.postfree/` folder. Secret values and fetched OAuth 2.0 tokens are protected with the OS keyring (DPAPI on Windows, Keychain on macOS, libsecret on Linux) and are never sent to the server.
- **Fast.** No UI-thread step over ~50 ms: file I/O, git, imports, parsing and network all run in the background. Run with `--perf` to see the timings yourself.
- **Bring your collections.** Import from Postman, Insomnia, OpenAPI / Swagger and cURL, and export back out. Imported scripts move to the `pf.*` scripting API automatically.
- **One workspace for the whole backend.** The database, broker and server behind an API sit next to its requests, and are shared with the team the same way.

## Features

A summary; every feature has a page in the [user guide](docs/site/user-guide/index.md). Items marked * are on `main` and not in the 0.5.0 release yet; [CHANGELOG.md](CHANGELOG.md) has the details.

### Requests

| | |
|---|---|
| **Protocols** | HTTP, GraphQL, WebSocket, gRPC (all four call types, via server reflection or `.proto`), server-sent events, Socket.IO, MQTT |
| **Bodies** | None, raw text, JSON, `x-www-form-urlencoded`, multipart form data, binary file, GraphQL query + variables |
| **Auth** | Inherit from parent, None, Basic, Bearer, API key (header or query), Digest, NTLM, OAuth 2.0 |
| **Variables** | `{{var}}` from globals, collections, environments and iteration data, with autocomplete and live resolution; dynamic values such as `{{$guid}}`; path variables (`/users/:id`)* |
| **Environments** | Folders with shared variables*, side-by-side compare*, locking to a collection*, rename a variable everywhere*, `.env` paste and copy* |
| **Cookies** | Per-workspace cookie jar with a cookie manager |
| **Code snippets** | cURL, C# `HttpClient`, JavaScript `fetch`, Python `requests`, Go, HTTPie, generated from exactly what the engine would send |
| **Import** | Postman collections and environments, Insomnia v4 and v5, OpenAPI 3 and Swagger 2, cURL |
| **Export** | Postman v2.1, OpenAPI 3.1, Insomnia v4, HAR, `.http`, cURL, and PostFree bundles without secrets* |

### Responses

- Pretty, Raw, Tree, Preview and Visualize views with code folding and find.
- **JSONPath filter** over the response body.
- **Response history** per request, with side-by-side **compare** of any two responses.
- Timing, size, headers, cookies and test results at a glance, and a **console** of everything sent in the session.

### Scripting and testing

Pre-request and post-response scripts run in an embedded JavaScript engine (Jint) with the `pf` API. Scripts written for `pm` keep working.

```js
pf.test("returns the created user", () => {
  pf.expect(pf.response.code).to.equal(201);
  const user = pf.response.json();
  pf.expect(user).to.have.property("id");
  pf.environment.set("userId", user.id);
});
```

- Chai-style assertions, `pf.sendRequest`, variables of every scope, and `setNextRequest` for flow control in the runner.
- `pf.sql.query` for read-only database checks and `pf.tools` for hashes, encodings and conversions.
- A **script library** of JavaScript modules shared through `require('scripts/…')`.
- Autocomplete, ready-made snippets*, and syntax and runtime errors marked on their line*.
- **Collection runner** with iterations, CSV / JSON data files and pass/fail per request.
- **Mock servers** that answer from saved examples, and **monitors** that run a collection on a schedule. Both run locally or on the server.

### Databases and message brokers

- **SQL client** for PostgreSQL and SQLite: explorer, schema-aware autocomplete, typed results grid, table data editor that shows its SQL before saving, query plans as a diagram, and a PostgreSQL server dashboard.
- **Database diagrams (ERD)**: view a schema or design one on the canvas, then review and apply the migration SQL.
- **RabbitMQ management**: live overview and charts, health panel, queues, exchanges and policies, and an editable topology map.

### Servers and infrastructure

- **Remote hosts (SSH)**: saved hosts in folders with jump hosts and tunnels, terminals, an SFTP file browser with edit in place, and one command on many hosts.
- **Server management** for Linux hosts: health summary and live charts, plus a merged view of journal, file and container logs.
- **Remote desktop (RDP)** and a built-in **VNC viewer***.
- **Ansible**: build playbooks, inventories and roles from forms, saved as plain Ansible files, and run them with results per host.
- **Proxmox VE***: guests, consoles, cloud-init, storage, backups, firewall, HA, Ceph, SDN and a network map; Proxmox Backup Server too.
- **Infrastructure inventory** of hardware, systems, services and networks, with a rack builder and `{{infra.…}}` variables.

### Tools

- **Developer tools**: encoders, hashes, JWTs, certificates, data converters and text tools that run on your computer.
- **Network tools**: connectivity diagnosis, device scan, DNS, traceroute, ping and ports, TLS check, host monitor and live traffic.
- **Terminal** tabs with your own shell.
- **Assistant** (off until you set it up): writes tests and explains responses with a language model you choose, hosted or local.
- **MCP server** (off by default): lets MCP clients on your computer list, create and send requests in the open workspace.
- **Plugins**: install local `.pfplugin` packages, or [write your own](docs/site/developer/writing-plugins.md). Plugins are not sandboxed, so install only ones you trust.

### The app

- Dockable, floatable panes, and tabs with most-recently-used switching and reopen-closed-tab.
- **Quick open** (`Ctrl+P`), **command palette** (`Ctrl+Shift+P`), and shortcuts you can rebind, with a cheat sheet (`F1`).
- Session **drafts**: unsaved edits survive restarts, with an "unsaved changes" overview.
- Light and dark themes, comfortable and compact density, zoom, and bundled JetBrains Mono.
- **Git built in**: history, diffs, blame, branches, merge and pull requests. Changes commit automatically, or turn that off in Preferences and commit yourself.

### Collaboration (with the server)

- Sign in, create shared workspaces and invite people by code with **Viewer / Editor / Owner** roles.
- Sync is plain git push/pull against the server, with a conflict-resolution dialog when edits collide.
- **Realtime presence** and live updates: see who is in the workspace and get their changes as they save.
- **Pull requests** with comments, plus **hosted mocks** and **server-side monitors** that keep running when nobody has the app open.

## Quick start

### Install the desktop app

Download a package from the [latest release](https://github.com/almesalati/PostFree/releases/latest). The builds are self-contained: no .NET install needed.

| Platform | File | Notes |
|---|---|---|
| Windows x64 | `PostFree-<version>-win-x64-setup.exe` | Installer. SmartScreen may warn: the builds aren't code-signed yet |
| Windows x64 | `PostFree-<version>-win-x64.exe` | Portable single file |
| macOS (Apple Silicon) | `PostFree-<version>-osx-arm64.dmg` / `.zip` | Not notarized: the first time, right-click PostFree.app → **Open** |
| Linux x64 | `PostFree-<version>-x86_64.AppImage` | `chmod +x` and run |
| Linux x64 | `PostFree-<version>-linux-x64.tar.gz` | Unpack anywhere and run `AppRun` |

Or run the current `main` from source (needs the .NET 10 SDK):

```powershell
dotnet run --project src/PostFree.Avalonia
```

Then create a workspace in any folder, or import a Postman, Insomnia, OpenAPI or cURL source from the welcome screen.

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
├── databases/                       # SQL connections, saved queries, diagrams
├── brokers/                         # RabbitMQ brokers
├── hosts/                           # SSH and remote desktop hosts, command snippets
├── proxmox/                         # Proxmox connections, cloud-init profiles
├── infrastructure/                  # inventory (YAML)
├── ansible/                         # plain playbooks, inventories and roles
├── scripts/                         # script library: JavaScript modules and SQL
└── .postfree/                       # local only, never committed
    ├── state.json                   # active environment, current values, passwords and tokens (secrets keyring-protected)
    └── ...                          # cookies, drafts, response history, monitor runs
```

Folders appear when their first item is saved. Every file is described in the [workspace format reference](docs/site/workspace-format/index.md).

Writes are atomic (temp file + rename), unchanged files are never rewritten, and the format is pinned by a test, so upgrading PostFree won't churn your repo.

App-wide settings live in the `PostFree.Avalonia` folder of your application data (`%AppData%` on Windows). Running from the repo keeps them in the git-ignored `artifacts/appdata/` instead.

## Collaboration server

ASP.NET Core minimal APIs with ASP.NET Core Identity bearer tokens, EF Core on PostgreSQL, and `git http-backend` for the repos.

| Area | Endpoints |
|---|---|
| Auth | `/auth/register`, `/auth/login`, `/auth/refresh`, … (ASP.NET Core Identity) |
| Me | `GET` / `PATCH /me` |
| Workspaces | `GET` / `POST /workspaces`, `GET` / `PATCH` / `DELETE /workspaces/{id}` |
| Members | `GET /workspaces/{id}/members`, `PUT` / `DELETE /workspaces/{id}/members/{userId}` |
| Invites | `GET` / `POST /workspaces/{id}/invites`, `DELETE …/invites/{code}`, `POST /invites/{code}/redeem` |
| Branches and settings | `GET` / `DELETE /workspaces/{id}/branches`, `GET` / `PUT /workspaces/{id}/settings` |
| Pull requests | `GET` / `POST /workspaces/{id}/pulls`, `GET` / `PATCH …/pulls/{number}`, `GET` / `POST …/{number}/comments`, `POST …/{number}/merge` |
| Git remote | `/git/{workspaceId}.git/…` (smart HTTP: clone, fetch, push) |
| Realtime | SignalR hub at `/hubs/workspace` (presence and live item changes) |
| Mocks | `GET` / `PUT /workspaces/{id}/mocks/{collectionId}`, served at `/mock/{workspaceId}/{collectionId}/…` |
| Monitors | `GET /workspaces/{id}/monitors/runs`, `POST /workspaces/{id}/monitors/{monitorId}/run` |
| Admin | `/admin/stats`, `/admin/users[/{id}[/password]]`, `/admin/workspaces[/{id}[/members[/{userId}]]]`, `/admin/settings`, `/admin/health`, `/admin/connections`, `/admin/logs`, `/admin/files` (Admin role only) |
| Health | `GET /health` |

See the [REST API reference](docs/site/server/rest-api.md) for the details. The OpenAPI document is available in the Development environment.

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
        Http[HttpEngine · WebSocket · gRPC · MQTT]
        Ops[SQL · RabbitMQ · SSH · Proxmox · Ansible]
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

    UI --> Store & Http & Ops & Script & Git & Client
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
| `Ctrl+P` | Quick open (requests, hosts, databases, …) |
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
| `Ctrl+Alt+D` / `Ctrl+Alt+M` | Databases / message brokers |
| `Ctrl+Alt+H` / `Ctrl+Alt+P` | Remote hosts / Proxmox VE |
| `Ctrl+Alt+A` / `Ctrl+Alt+J` | Ansible / script library |
| `Ctrl+Alt+T` | Developer tools |

## Development

**Requirements:** .NET 10 SDK, Docker for the server stack and server tests. The installer needs Windows and [Inno Setup 6](https://jrsoftware.org/isinfo.php); the macOS package needs Xcode command-line tools.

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

# Desktop timing log and UI-stall watchdog → artifacts/appdata/perf.log
dotnet run --project src/PostFree.Avalonia -- --perf

# Windows installer and portable exe → artifacts/installer
# (macOS: packaging/macos/build-app.sh, Linux: packaging/linux/build-appimage.sh)
pwsh installer/build.ps1 -Version 1.0.0
```

### Repository layout

```text
src/
  PostFree.Core/       UI-free library: model, storage, protocols, scripting, git, SQL, brokers, SSH, Proxmox, Ansible, …
  PostFree.Avalonia/   Desktop app: Views, Themes (design tokens, palettes, density), Ui seam, perf harness
  PostFree.Desktop/    Retired WPF app; its ViewModels, Shortcuts and AppSettings are the desktop app's linked source
  PostFree.Server/     Minimal API feature slices, EF Core data, SignalR hub, git proxy, monitor scheduler
  PostFree.Plugins.Abstractions/  The contract plugins compile against
  PostFree.Plugins.Tool/          postfree-plugin: checks and packs plugins
samples/               Sample plugin
templates/             dotnet new template for plugins
tests/                 Core, Avalonia (headless UI), Server and plugin test projects
docker/                Dockerfile and compose stack, SSH test servers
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

Read the full documentation at **[almesalati.github.io/PostFree](https://almesalati.github.io/PostFree/)**. Its source is in `docs/site`: the [user guide](docs/site/user-guide/index.md), the [`pf` API reference](docs/site/user-guide/pf-api.md), the [workspace format](docs/site/workspace-format/index.md), the [server guide](docs/site/server/index.md) and the [developer guide](docs/site/developer/index.md). To contribute, start with [CONTRIBUTING.md](CONTRIBUTING.md). Build and preview the site with `dotnet docfx docs/site/docfx.json --serve`.

## License

PostFree (the desktop app, the Core library and the collaboration server) is free and open source under the [MIT License](LICENSE). Bundled third-party components keep their own licenses; see [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

## Support

PostFree is free, and it will stay free. If it saves you time, please consider supporting its development: star the repository, report bugs, share it with others, and if you can, sponsor me. I'm a developer in Libya, where most payment platforms don't work yet, so a sponsor link will appear here as soon as one does.

Copyright (c) 2026 Almesalati.
