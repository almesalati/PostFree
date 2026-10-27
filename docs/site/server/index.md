# Server overview

The PostFree server is optional. The desktop app works fully offline against a local workspace folder; the server adds shared workspaces, accounts and a few hosted features. A workspace on the server is a bare git repository plus some rows in PostgreSQL, and the app syncs with it through ordinary git over HTTP.

## What the server does

| Area | What it provides |
| --- | --- |
| Accounts | Email and password accounts (ASP.NET Core Identity), bearer access tokens and refresh tokens, optional display names, a server-wide `Admin` role. |
| Workspaces | Create, rename and delete workspaces; members with the roles `Viewer`, `Editor` and `Owner`; single-use invite codes. |
| Git remote | Smart-HTTP git at `/git/{workspaceId}.git`, served by `git http-backend`, with per-branch ownership and an optional protected `main`. |
| Branches and pull requests | Branch owners, pull requests with comments, merges done on the server. |
| Realtime | A SignalR hub that relays item edits and presence between open apps, and announces pushes, branch changes and pull request changes. |
| Hosted mocks | A collection's saved examples served at `/mock/{workspaceId}/{collectionId}/...`. |
| Monitors | A background scheduler that runs the monitors defined in each workspace and keeps their results. |
| Administration | User management, a workspace overview and the sign-up policy, for accounts in the `Admin` role. |

See [Workspaces and git](workspaces.md), [Realtime](realtime.md), [Hosted mocks and monitors](mocks-and-monitors.md) and [Administration](administration.md) for each area, and the [REST API reference](rest-api.md) for every endpoint.

## Components

The server is one ASP.NET Core process (`PostFree.Server`) that shares the `PostFree.Core` library with the desktop app. Features are grouped as vertical slices: Admin, Branches, Git, Invites, Me, Members, Mocks, Monitors, PullRequests, Realtime and Workspaces.

| Component | Role |
| --- | --- |
| Minimal API endpoints | JSON REST API. Enums are sent as strings, errors as RFC 9457 problem details. |
| ASP.NET Core Identity | Accounts and roles, stored with EF Core in PostgreSQL. The Identity API endpoints are mounted under `/auth`. |
| `git http-backend` | Runs as a CGI process per git request. The server reads the ref updates of every push and checks them before git sees them. |
| SignalR hub | `/hubs/workspace`. Presence is kept in memory. |
| Workspace mirrors | One working copy per workspace, checked out at the tip of `main`, so hosted mocks and monitors can read the workspace files. |
| Monitor scheduler | A hosted background service that checks for due monitors every 30 seconds. |
| Health check | `/health`, which includes a database check. |

The server applies pending EF Core migrations at startup, then provisions the first admin if one is configured (see [Deploy](deploy.md) and [Administration](administration.md)).

## Where data is stored

### PostgreSQL

| Table | Contents |
| --- | --- |
| `AspNetUsers` | Accounts: email, password hash, lockout state, plus `DisplayName` and `LastSeenAt`. |
| `AspNetRoles`, `AspNetUserRoles` | The `Admin` role and who has it. |
| `AspNetUserClaims`, `AspNetUserLogins`, `AspNetUserTokens`, `AspNetRoleClaims` | Standard Identity tables. |
| `Settings` | A single row with server settings changed at runtime: the registration mode (`Open` or `AdminOnly`). |
| `Workspaces` | Id, name, creation time and creator, the `RequirePullRequests` flag and the last pull request number handed out. |
| `Members` | Workspace id, user id and role. |
| `Invites` | Invite code, workspace, role, expiry, creator, and who redeemed it when. |
| `Branches` | Branch name and owner per workspace. |
| `PullRequests` | Pull requests: number, title, description, source and target branch, author, state, merge details. |
| `PullRequestComments` | Comments on pull requests. |
| `MockSettings` | Per workspace and collection: whether the hosted mock is enabled and whether it is public. |
| `MonitorRuns` | Monitor run results (per-request results as a `jsonb` column), the newest 100 per monitor. |

Deleting a workspace removes its members, invites, mock settings, monitor runs, branches and pull requests with it.

### File system

| Path (container) | Setting | Contents |
| --- | --- | --- |
| `/data/repos` | `Storage:ReposPath` | One bare git repository per workspace, `{id}.git`. This is the workspace content itself. |
| `/data/keys` | `Storage:KeysPath` | The ASP.NET Core Data Protection key ring that encrypts access and refresh tokens. If it is lost, every issued token stops working and users sign in again. |
| `/data/mirrors` | `Storage:MirrorsPath` | Working copies of `main` per workspace, used by hosted mocks, monitors and the admin statistics. They are rebuilt from the bare repositories when missing. |

Realtime messages and presence are never stored. The workspace content lives only in git; the database holds accounts, membership and the server-side features around it.

## How the app talks to the server

| Channel | Used for | Authentication |
| --- | --- | --- |
| REST over HTTP(S) | Sign-in, workspaces, members, invites, branches, pull requests, mock settings, monitor runs, administration. | `Authorization: Bearer <access token>`. The app refreshes the token through `/auth/refresh` when it is within a minute of expiry or a call returns 401. |
| Git smart HTTP | Clone, pull and push of the workspace repository at `/git/{workspaceId}.git`. | HTTP Basic: any username, the current access token as the password. |
| SignalR (`/hubs/workspace`) | Presence, live item edits, push, branch and pull request notifications. | The access token, as a bearer header or the `access_token` query parameter. |

Every authenticated request, whichever channel it uses, is also checked against the account's current status: disabled and deleted accounts are refused even while their tokens are still valid.

> [!NOTE]
> Presence, the per-repository write lock and the account status cache are kept in process memory, so the server is designed to run as a single instance.

Client-side details are in [Collaboration](../user-guide/collaboration.md).
