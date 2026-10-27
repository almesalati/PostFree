---
_layout: landing
---

# PostFree

PostFree is an API client for HTTP, GraphQL, WebSocket and gRPC. It is a desktop app for Windows, macOS and Linux that works fully offline, plus an optional self-hosted server for teams.

- **A workspace is a git repo.** Collections, folders, requests, environments and monitors are plain JSON files, one per item, written with stable bytes and LF line endings so they diff and review cleanly.
- **Local state stays local.** Current variable values, secrets, cookies, drafts and response history live in the gitignored `.postfree/` folder inside the workspace. Secrets are encrypted with the OS keyring (DPAPI on Windows, Keychain on macOS, libsecret on Linux) and never sent to the server.
- **The server is optional.** It adds accounts, shared workspaces with an authenticated git remote, invites, live presence and updates, branches and pull requests, hosted mock servers and scheduled monitors.

## Documentation

| Section | What it covers |
|---|---|
| [User guide](user-guide/index.md) | Installing the app, workspaces, requests, auth, variables, responses, scripts and the `pm` API, the collection runner, mocks, monitors, import, git, preferences and shortcuts. |
| [Workspace format](workspace-format/index.md) | The on-disk layout, the JSON schema of every file, and what lives in `.postfree/`. |
| [Server](server/index.md) | Deploying the collaboration server with Docker, configuration, administration, the git remote, realtime, hosted mocks and monitors, and the REST API. |
| [Developer guide](developer/index.md) | Architecture, building, testing, the performance harness, packaging and contribution conventions. |
| [API reference](api/index.md) | The public API of the `PostFree.Core` library. |

## Quick start

1. [Install the app](user-guide/install.md) for your platform.
2. [Create or open a workspace](user-guide/workspaces.md): any folder becomes a git repo of JSON files.
3. [Send your first request](user-guide/http-requests.md), or [import](user-guide/import-export.md) a Postman, Insomnia, OpenAPI or cURL source.
4. To work with a team, [deploy the server](server/deploy.md) and [connect to it](user-guide/collaboration.md).
