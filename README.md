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

[Documentation](https://almesalati.github.io/PostFree/) · [Install](#install) · [Collaboration server](#collaboration-server) · [Development](#development) · [License](#license) · [Support](#support)

<br />

<img src="docs/images/request-dark.png" alt="A POST request with its JSON body and the pretty-printed response, dark theme" width="900" />

</div>

> Made with [Claude](https://claude.com/product/claude-code).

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

## What's inside

| | |
|---|---|
| **Requests** | HTTP, GraphQL, WebSocket, gRPC, SSE, Socket.IO and MQTT, with environments, auth, cookies and code snippets |
| **Testing** | `pf.*` scripts (`pm` scripts keep working), collection runner, mock servers, monitors |
| **Data** | PostgreSQL and SQLite client, database diagrams, RabbitMQ management |
| **Servers** | SSH, SFTP, RDP, VNC, Ansible, Proxmox VE, infrastructure inventory |
| **Tools** | Encoders, hashes, JWTs, certificates, network diagnosis, terminal |
| **Teamwork** | Built-in git, pull requests, realtime presence and shared workspaces |
| **Extending** | [Plugins](https://almesalati.github.io/PostFree/user-guide/plugins.html) and an [MCP server](https://almesalati.github.io/PostFree/user-guide/mcp.html) for the open workspace |

The [user guide](https://almesalati.github.io/PostFree/user-guide/index.html) covers all of it, and [CHANGELOG.md](CHANGELOG.md) lists what is new.

## Install

Download a package from the [latest release](https://github.com/almesalati/PostFree/releases/latest). The builds are self-contained: no .NET install needed.

| Platform | File | Notes |
|---|---|---|
| Windows x64 | `PostFree-<version>-win-x64-setup.exe` | Installer. SmartScreen may warn: the builds aren't code-signed yet |
| Windows x64 | `PostFree-<version>-win-x64.exe` | Portable single file |
| macOS (Apple Silicon) | `PostFree-<version>-osx-arm64.dmg` / `.zip` | Not notarized: the first time, right-click PostFree.app → **Open** |
| Linux x64 | `PostFree-<version>-x86_64.AppImage` | `chmod +x` and run |
| Linux x64 | `PostFree-<version>-linux-x64.tar.gz` | Unpack anywhere and run `AppRun` |

Then create a workspace in any folder, or import a Postman, Insomnia, OpenAPI or cURL source from the welcome screen.

## Collaboration server

Optional and self-hosted. This starts PostgreSQL and the server on `http://localhost:8080`:

```powershell
docker compose -f docker/compose.yaml up -d --build
```

> [!IMPORTANT]
> For anything beyond localhost, put a TLS-terminating reverse proxy in front of the server and have it send `X-Forwarded-*` headers. Set `POSTGRES_PASSWORD` instead of using the default.

See the [server guide](https://almesalati.github.io/PostFree/server/index.html) for deployment, administration and the REST API.

## Development

Needs the .NET 10 SDK, and Docker for the server and its tests.

```powershell
dotnet run --project src/PostFree.Avalonia          # run the app
dotnet build PostFree.slnx                          # build everything (warnings are errors)
dotnet test --project tests/PostFree.Core.Tests     # also PostFree.Avalonia.Tests and PostFree.Server.Tests
```

The [developer guide](https://almesalati.github.io/PostFree/developer/index.html) covers the architecture, testing, packaging, [contributing](https://almesalati.github.io/PostFree/developer/contributing.html) and [writing plugins](https://almesalati.github.io/PostFree/developer/writing-plugins.html). The documentation's source is in [docs/site](docs/site).

## License

PostFree (the desktop app, the Core library and the collaboration server) is free and open source under the [MIT License](LICENSE). Bundled third-party components keep their own licenses; see [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

## Support

PostFree is free, and it will stay free. If it saves you time, please consider supporting its development: star the repository, report bugs, share it with others, and if you can, sponsor me. I'm a developer in Libya, where most payment platforms don't work yet, so a sponsor link will appear here as soon as one does.

Copyright (c) 2026 Almesalati.
