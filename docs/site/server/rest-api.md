# REST API reference

Every HTTP endpoint the server maps, grouped by feature. The request and response types are the records in `PostFree.Core.Server` (`Contracts.cs`), which the app's `PostFreeClient` also uses.

## Conventions

| Item | Details |
| --- | --- |
| Base URL | The server root, for example `https://postfree.example.com/`. Routes below are relative to it. |
| Bodies | JSON, camelCase property names. GUIDs are strings, timestamps are ISO 8601 with offset, `TimeSpan` values are `"hh:mm:ss.fffffff"` strings. |
| Enums | Strings: `WorkspaceRole` is `Viewer`, `Editor` or `Owner`; `PullRequestState` is `Open`, `Merged` or `Closed`; `MergeStrategy` is `MergeCommit` or `Squash`; `RegistrationMode` is `Open` or `AdminOnly`. |
| Authentication | `Authorization: Bearer <accessToken>` from [`/auth/login`](#authentication) or [`/auth/refresh`](#authentication). Git and the realtime hub have their own rules, noted below. |
| Errors | RFC 9457 problem details (`application/problem+json`) with a `title`. Validation errors are `400` with an `errors` object mapping a field name to messages. |

### Access levels

| Level | Meaning |
| --- | --- |
| Anonymous | No token needed. |
| Authenticated | Any signed-in, active account. |
| Member | The caller has any role in the workspace `{id}`. |
| Editor | Role `Editor` or `Owner` in the workspace. |
| Owner | Role `Owner` in the workspace. |
| Admin | The account is in the server's `Admin` role. |

Status codes that apply everywhere and aren't repeated per endpoint:

| Status | When |
| --- | --- |
| 401 | No token, or an invalid or expired token, on an endpoint that needs one. |
| 403 | The account is disabled (checked on every authenticated request, cached up to 30 seconds), or an `/admin` route called by a non-admin. |
| 404 | The caller isn't a member of the workspace in the route. The server answers as if the workspace didn't exist. |

## Endpoint summary

| Method | Route | Access |
| --- | --- | --- |
| POST | `/auth/register` | Anonymous (refused in `AdminOnly` mode) |
| POST | `/auth/login` | Anonymous |
| POST | `/auth/refresh` | Anonymous (refresh token in body) |
| GET | `/auth/confirmEmail` | Anonymous |
| POST | `/auth/resendConfirmationEmail` | Anonymous |
| POST | `/auth/forgotPassword` | Anonymous |
| POST | `/auth/resetPassword` | Anonymous |
| POST | `/auth/manage/2fa` | Authenticated |
| GET | `/auth/manage/info` | Authenticated |
| POST | `/auth/manage/info` | Authenticated |
| GET | `/me` | Authenticated |
| PATCH | `/me` | Authenticated |
| GET | `/workspaces` | Authenticated |
| POST | `/workspaces` | Authenticated |
| GET | `/workspaces/{id}` | Member |
| PATCH | `/workspaces/{id}` | Owner |
| DELETE | `/workspaces/{id}` | Owner |
| GET | `/workspaces/{id}/members` | Member |
| PUT | `/workspaces/{id}/members/{userId}` | Owner |
| DELETE | `/workspaces/{id}/members/{userId}` | Owner, or the member themselves |
| POST | `/workspaces/{id}/invites` | Owner |
| GET | `/workspaces/{id}/invites` | Owner |
| DELETE | `/workspaces/{id}/invites/{code}` | Owner |
| POST | `/invites/{code}/redeem` | Authenticated |
| GET | `/workspaces/{id}/branches` | Member |
| DELETE | `/workspaces/{id}/branches?name=` | Branch owner |
| GET | `/workspaces/{id}/settings` | Member |
| PUT | `/workspaces/{id}/settings` | Owner |
| GET | `/workspaces/{id}/pulls` | Member |
| POST | `/workspaces/{id}/pulls` | Editor |
| GET | `/workspaces/{id}/pulls/{number}` | Member |
| PATCH | `/workspaces/{id}/pulls/{number}` | Author, or target branch owner |
| GET | `/workspaces/{id}/pulls/{number}/comments` | Member |
| POST | `/workspaces/{id}/pulls/{number}/comments` | Member |
| POST | `/workspaces/{id}/pulls/{number}/merge` | Target branch owner |
| GET | `/workspaces/{id}/mocks/{collectionId}` | Editor |
| PUT | `/workspaces/{id}/mocks/{collectionId}` | Editor |
| any | `/mock/{workspaceId}/{collectionId}/{**path}` | Anonymous (public mock) or Member (private mock) |
| GET | `/workspaces/{id}/monitors/runs` | Member |
| POST | `/workspaces/{id}/monitors/{monitorId}/run` | Editor |
| GET | `/admin/stats` | Admin |
| GET | `/admin/users` | Admin |
| POST | `/admin/users` | Admin |
| PATCH | `/admin/users/{userId}` | Admin |
| POST | `/admin/users/{userId}/password` | Admin |
| DELETE | `/admin/users/{userId}` | Admin |
| GET | `/admin/workspaces` | Admin |
| DELETE | `/admin/workspaces/{id}` | Admin |
| GET | `/admin/workspaces/{id}/members` | Admin |
| POST | `/admin/workspaces/{id}/members` | Admin |
| PUT | `/admin/workspaces/{id}/members/{userId}` | Admin |
| DELETE | `/admin/workspaces/{id}/members/{userId}` | Admin |
| GET | `/admin/settings` | Admin |
| PUT | `/admin/settings` | Admin |
| GET | `/admin/logs` | Admin |
| GET | `/admin/files`, `/admin/files/content`, `/admin/files/download` | Admin |
| GET | `/admin/health` | Admin |
| GET | `/admin/connections` | Admin |
| GET | `/admin/workspaces/{id}/repo` | Admin |
| POST | `/admin/workspaces/{id}/gc` | Admin |
| GET, POST | `/git/{workspaceId}.git/{**path}` | Member, HTTP Basic (push: Editor) |
| SignalR | `/hubs/workspace` | Authenticated |
| GET | `/health` | Anonymous |
| GET | `/openapi/v1.json` | Anonymous, Development environment only |

`{id}`, `{workspaceId}`, `{collectionId}` and `{monitorId}` must be GUIDs and `{number}` an integer; other values don't match the route (404).

## Authentication

The `/auth` group is ASP.NET Core Identity's standard API (`MapIdentityApi`), mounted under `/auth`. The app uses `register`, `login` and `refresh`. The server configures no email sender, so the email-based routes send nothing.

### POST /auth/register

Creates an account. Anonymous.

- Body: `{ "email": string, "password": string }`
- 200, empty body.
- 400: validation problem from Identity (invalid or duplicate email, password rules), keyed by Identity error codes.
- 403: `Registration is disabled; ask the server admin.` when the registration mode is `AdminOnly`.

### POST /auth/login

Signs in. Anonymous.

- Query: `useCookies` and `useSessionCookies` (booleans, optional) switch to Identity's cookie sign-in instead of tokens.
- Body: `{ "email": string, "password": string, "twoFactorCode": string?, "twoFactorRecoveryCode": string? }`
- 200: `AuthTokens` `{ "tokenType": "Bearer", "accessToken": string, "expiresIn": long (seconds), "refreshToken": string }`
- 401: problem details; wrong credentials, a locked-out or disabled account.

### POST /auth/refresh

Exchanges a refresh token for new tokens. Anonymous.

- Body: `{ "refreshToken": string }`
- 200: `AuthTokens`, with a new refresh token.
- 401: expired or invalid refresh token, or the account changed since it was issued (disabled, password reset).

The server doesn't change Identity's token lifetimes; `expiresIn` in the login and refresh responses gives the access token's lifetime.

### GET /auth/confirmEmail

Query: `userId`, `code`, `changedEmail` (optional). 200 with a text message, or 401.

### POST /auth/resendConfirmationEmail

Body: `{ "email": string }`. Always 200.

### POST /auth/forgotPassword

Body: `{ "email": string }`. Always 200, also for unknown emails.

### POST /auth/resetPassword

Body: `{ "email": string, "resetCode": string, "newPassword": string }`. 200, or 400.

### POST /auth/manage/2fa

Authenticated. Body: `{ "enable": bool?, "twoFactorCode": string?, "resetSharedKey": bool, "resetRecoveryCodes": bool, "forgetMachine": bool }`. 200 with `{ "sharedKey": string, "recoveryCodesLeft": int, "recoveryCodes": string[]?, "isTwoFactorEnabled": bool, "isMachineRemembered": bool }`, 400 or 404.

### GET /auth/manage/info

Authenticated. 200 with `{ "email": string, "isEmailConfirmed": bool }`, or 404.

### POST /auth/manage/info

Authenticated. Body: `{ "newEmail": string?, "newPassword": string?, "oldPassword": string? }`. Changing the password needs `oldPassword`. 200 with the same shape as `GET`, 400 or 404.

## Me

### GET /me

Authenticated. 200: `MeResponse` `{ "id": string, "email": string, "displayName": string?, "isAdmin": bool }`.

### PATCH /me

Authenticated. Sets the caller's display name.

- Body: `UpdateMeRequest` `{ "displayName": string? }`. Blank clears it; the value is trimmed.
- 200: `MeResponse`.
- 400: `displayName` longer than 100 characters.

## Workspaces

`WorkspaceDto`: `{ "id": Guid, "name": string, "createdAt": DateTimeOffset, "createdBy": string (user id), "role": WorkspaceRole }`, where `role` is the caller's role.

### GET /workspaces

Authenticated. 200: `WorkspaceDto[]`, the workspaces the caller is a member of, by name.

### POST /workspaces

Authenticated. Creates a workspace and its empty bare repository; the caller becomes `Owner`.

- Body: `WorkspaceNameRequest` `{ "name": string }`
- 201: `WorkspaceDto`, `Location: /workspaces/{id}`.
- 400: `name` missing or longer than 200 characters (after trimming).

### GET /workspaces/{id}

Member. 200: `WorkspaceDto`. 404 otherwise.

### PATCH /workspaces/{id}

Owner. Renames.

- Body: `{ "name": string }`
- 200: `WorkspaceDto`.
- 400: invalid name. 403: `Only owners can rename a workspace.`

### DELETE /workspaces/{id}

Owner. Deletes the workspace, everything attached to it in the database, its repository and its mirror.

- 204. 403: `Only owners can delete a workspace.`

## Members

`MemberDto`: `{ "userId": string, "email": string, "displayName": string?, "role": WorkspaceRole }`.

### GET /workspaces/{id}/members

Member. 200: `MemberDto[]`, by email.

### PUT /workspaces/{id}/members/{userId}

Owner. Changes a member's role.

- Body: `RoleRequest` `{ "role": WorkspaceRole }`
- 204.
- 403: `Only owners can change roles.` 404: the user isn't a member. 409: `The last owner can't be demoted.`

### DELETE /workspaces/{id}/members/{userId}

Owner for any member; any member for themselves (leaving).

- 204.
- 403: `Only owners can remove other members.` 404: the user isn't a member. 409: `The last owner can't leave; promote someone else or delete the workspace.`

## Invites

`InviteDto`: `{ "code": string, "workspaceId": Guid, "role": WorkspaceRole, "expiresAt": DateTimeOffset, "createdBy": string, "redeemedBy": string?, "redeemedAt": DateTimeOffset? }`.

### POST /workspaces/{id}/invites

Owner. Creates a single-use code valid for 7 days.

- Body: `RoleRequest` `{ "role": WorkspaceRole }`, the role the invite grants.
- 201: `InviteDto`, `Location: /workspaces/{id}/invites/{code}`.
- 403: `Only owners can manage invites.`

### GET /workspaces/{id}/invites

Owner. 200: `InviteDto[]`, including redeemed ones, latest expiry first. 403 for non-owners.

### DELETE /workspaces/{id}/invites/{code}

Owner. 204, 403, or 404 when the code doesn't exist in this workspace.

### POST /invites/{code}/redeem

Authenticated. Joins the invite's workspace with its role.

- No body.
- 200: `WorkspaceDto` of the joined workspace.
- 404: unknown code. 409: `You're already a member of this workspace.` 410: `This invite has expired or was already used.`

## Branches and workspace settings

### GET /workspaces/{id}/branches

Member. 200: `BranchDto[]` `{ "name": string, "ownerId": string, "ownerName": string, "isDefault": bool, "createdAt": DateTimeOffset }`, `main` first, then by name. `ownerName` is the owner's display name, else their email.

### DELETE /workspaces/{id}/branches?name={branch}

The branch's owner (the workspace's Owners for a branch without a recorded owner). Deletes the branch from the server repository.

- 204. Sends `BranchesChanged` on the realtime hub.
- 400: `name` missing. 403: `The default branch can't be deleted.` or `Only the branch's owner can delete it.` 404: no such branch.

### GET /workspaces/{id}/settings

Member. 200: `WorkspaceSettingsDto` `{ "requirePullRequests": bool }`.

### PUT /workspaces/{id}/settings

Owner. Body and 200 response: `WorkspaceSettingsDto`. 403: `Only owners can change workspace settings.`

## Pull requests

`PullRequestDto`:

| Field | Type | Notes |
| --- | --- | --- |
| `workspaceId` | Guid | |
| `number` | int | Per workspace, from 1. |
| `title` | string | |
| `description` | string? | |
| `sourceBranch`, `targetBranch` | string | |
| `authorId`, `authorName` | string | Name is the display name, else the email, else the id. |
| `state` | PullRequestState | |
| `createdAt`, `updatedAt` | DateTimeOffset | `updatedAt` also moves on new comments. |
| `mergedById`, `mergedByName` | string? | |
| `mergedAt` | DateTimeOffset? | |
| `mergeSha` | string? | The target's tip after the merge. |
| `commentCount` | int | |

`PullRequestCommentDto`: `{ "id": Guid, "number": int, "authorId": string, "authorName": string, "body": string, "at": DateTimeOffset }`.

Every change to a pull request sends `PullRequestChanged` with the updated `PullRequestDto` on the realtime hub.

### GET /workspaces/{id}/pulls

Member. Query: `state` (optional `PullRequestState`). 200: `PullRequestDto[]`, newest first.

### POST /workspaces/{id}/pulls

Editor.

- Body: `CreatePullRequestRequest` `{ "title": string, "description": string?, "sourceBranch": string, "targetBranch": string }`
- 201: `PullRequestDto`, `Location: /workspaces/{id}/pulls/{number}`.
- 400: `title` missing or over 200 characters; `description` over 20,000 characters; branches missing or equal; `Branch '{name}' isn't on the server; push it first.`
- 403: `Viewers can't open pull requests.`
- 409: `Pull request #{n} from {source} into {target} is already open.`

### GET /workspaces/{id}/pulls/{number}

Member. 200: `PullRequestDto`, or 404.

### PATCH /workspaces/{id}/pulls/{number}

Edits, closes or reopens. Null fields are left unchanged.

- Body: `UpdatePullRequestRequest` `{ "title": string?, "description": string?, "state": PullRequestState? }`
- Title and description: the author only. State `Closed` or `Open`: the author or the target branch's owner.
- 200: `PullRequestDto`.
- 400: invalid title or description; `Merge a pull request through its merge action.` for `state: "Merged"`.
- 403: `Only the author can edit a pull request.` or `Only the author or the target branch's owner can close or reopen a pull request.`
- 409: `The pull request is already merged.`, or reopening while another pull request for the same branches is open.

### GET /workspaces/{id}/pulls/{number}/comments

Member. 200: `PullRequestCommentDto[]`, oldest first. 404 for an unknown number.

### POST /workspaces/{id}/pulls/{number}/comments

Member.

- Body: `AddCommentRequest` `{ "body": string }`
- 201: `PullRequestCommentDto`.
- 400: `Comment is required and at most 10,000 characters.` 404: unknown number.

### POST /workspaces/{id}/pulls/{number}/merge

The target branch's owner (for `main`, the workspace's Owners). Merges inside the server repository.

- Body: `MergePullRequestRequest` `{ "strategy": MergeStrategy (default "MergeCommit"), "deleteSourceBranch": bool (default false) }`
- 200: the merged `PullRequestDto`. Also sends `Pushed` for the target branch and `BranchesChanged`.
- 403: `Only the owner of {target} can merge into it.`
- 409: `Only open pull requests can be merged.`; `The source or target branch no longer exists on the server.`; or `The branches have conflicting changes.` with the paths in `detail` and in a `conflicts` array.

`deleteSourceBranch` only deletes the source if the caller owns it and it isn't `main`.

## Hosted mocks

`MockSettingsDto`: `{ "workspaceId": Guid, "collectionId": Guid, "isPublic": bool, "enabled": bool }`.

### GET /workspaces/{id}/mocks/{collectionId}

Editor. 200: `MockSettingsDto` (both flags `false` if never set). 403: `Only editors can manage mocks.`

### PUT /workspaces/{id}/mocks/{collectionId}

Editor.

- Body: `MockSettingsRequest` `{ "isPublic": bool, "enabled": bool }`
- 200: `MockSettingsDto`. 403 for Viewers.

### Any method: /mock/{workspaceId}/{collectionId}/{**path}

Serves the collection's examples from `main`. Anonymous for a public mock; a private one needs a bearer token of a workspace member.

- Optional headers: `x-mock-response-name`, `x-mock-response-code`.
- Response: the matched example's status, headers and body; 404 with `{"error": "..."}` when nothing matches.
- 401: private mock without a valid token. 404: mock not enabled, caller not a member, or collection not on `main`.

Not included in the OpenAPI document. Matching rules are in [Hosted mocks and monitors](mocks-and-monitors.md#matching).

## Monitors

`MonitorRunDto`: `{ "id": Guid, "workspaceId": Guid, "monitorId": Guid, "startedAt": DateTimeOffset, "duration": TimeSpan, "totalTests": int, "passedTests": int, "failedTests": int, "errors": int, "results": MonitorRequestResult[] }`.

`MonitorRequestResult`: `{ "name": string, "status": int?, "ms": long, "failedTests": string[], "error": string? }`.

### GET /workspaces/{id}/monitors/runs

Member. Query: `monitorId` (optional GUID), `take` (optional, default 20, clamped to 1..100). 200: `MonitorRunDto[]`, newest first.

### POST /workspaces/{id}/monitors/{monitorId}/run

Editor. Runs the monitor from `main` now and waits for it.

- 200: the stored `MonitorRunDto`.
- 403: `Only editors can run monitors.` 404: the monitor isn't defined on `main`.

## Administration

All `/admin` routes need the Admin policy: anonymous callers get 401, other accounts 403.

`AdminUserDto`: `{ "id": string, "email": string, "displayName": string?, "isAdmin": bool, "isDisabled": bool, "lastSeenAt": DateTimeOffset?, "workspaceCount": int }`.

`AdminWorkspaceDto`: `{ "id": Guid, "name": string, "createdAt": DateTimeOffset, "ownerEmail": string, "memberCount": int, "repoSizeBytes": long }`. `ownerEmail` is the first owner by email, or empty.

### GET /admin/stats

200: `ServerStatsDto` `{ "users": int, "admins": int, "disabledUsers": int, "workspaces": int, "monitors": int, "publicMocks": int, "version": string, "startedAt": DateTimeOffset }`. `monitors` counts monitors on `main` across all workspaces; `publicMocks` counts mocks that are enabled and public.

### GET /admin/users

Query: `search` (optional; case-insensitive substring of email or display name), `skip` (default 0), `take` (default 50).

- 200: `AdminUserPage` `{ "items": AdminUserDto[], "total": int }`, ordered by email.
- 400: `skip` negative, or `take` outside 1..200.

### POST /admin/users

Creates an account in any registration mode.

- Body: `CreateUserRequest` `{ "email": string, "password": string, "displayName": string?, "isAdmin": bool }`
- 201: `AdminUserDto`, `Location: /admin/users/{id}`.
- 400: invalid email, missing password, display name over 100 characters, or Identity errors (duplicate email, password rules) keyed by Identity error code.

### PATCH /admin/users/{userId}

Null fields are left unchanged.

- Body: `UpdateUserRequest` `{ "displayName": string?, "isAdmin": bool?, "isDisabled": bool? }`
- 200: `AdminUserDto`.
- 400: display name over 100 characters, or an Identity error.
- 404: no such user.
- 409: `You can't demote or disable yourself.` or `The last admin can't be demoted or disabled.`

Disabling locks the account out, rotates its security stamp (refresh tokens stop working), refuses its access tokens from the next request and closes its realtime connections. `isDisabled: false` lifts the lock.

### POST /admin/users/{userId}/password

- Body: `ResetPasswordRequest` `{ "newPassword": string }`
- 204. Also invalidates the user's refresh tokens.
- 400: missing password or Identity password rules. 404: no such user.

### DELETE /admin/users/{userId}

- 204. Memberships are removed with the account.
- 404: no such user.
- 409: `You can't delete yourself.`; `The last admin can't be deleted.`; or `The user is the only owner of some workspaces; add another owner or delete them first.` with the names in `detail` and a `workspaces` array of `{ "id", "name" }`.

### GET /admin/workspaces

200: `AdminWorkspaceDto[]`, by name.

### DELETE /admin/workspaces/{id}

204, or 404.

### GET /admin/workspaces/{id}/members

200: `MemberDto[]`, or 404.

### POST /admin/workspaces/{id}/members

Adds an existing account by email.

- Body: `AdminAddMemberRequest` `{ "email": string, "role": WorkspaceRole }`
- 204.
- 400: unknown role or missing email. 404: no such workspace, or `No user has that email.` 409: `The user is already a member; change their role instead.`

### PUT /admin/workspaces/{id}/members/{userId}

- Body: `RoleRequest` `{ "role": WorkspaceRole }`
- 204. 400: unknown role. 404: not a member. 409: `The last owner can't be demoted.`

### DELETE /admin/workspaces/{id}/members/{userId}

204. 404: not a member. 409: `The last owner can't be removed; add another owner or delete the workspace.`

### GET /admin/settings

200: `ServerSettingsDto` `{ "registration": RegistrationMode }`.

### PUT /admin/settings

Body and 200 response: `ServerSettingsDto`. 400: unknown registration mode.

### GET /admin/logs

The server's recent log entries from its in-memory buffer (`Logs:Capacity` entries, default 5,000; lost on restart). Query, all optional: `level` (minimum: `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`), `category` and `search` (case-insensitive substrings; `search` looks at the message, exception and category), `since` (DateTimeOffset), `afterId` / `beforeId` (ids are exclusive bounds), `take` (default 200, 1 to 1000).

- 200: `ServerLogPage` `{ "items": ServerLogEntryDto[], "total": int, "hasMore": bool }`: the newest `take` matches, oldest first; `total` counts every match within the bounds, `hasMore` says older matches exist (page back with `beforeId` = the first item's id).
- 400: `take` out of range.

`ServerLogEntryDto`: `{ "id": long, "time": DateTimeOffset, "level": ServerLogLevel, "category": string, "eventId": int, "eventName": string?, "message": string, "exception": string?, "traceId": string?, "scope": string? }`. Entries are masked as they are logged: `Bearer` / `Basic` values, `password`, `pwd`, `secret`, `token`, `api_key`, `authorization` and `cookie` key-value pairs (query strings, connection strings, JSON, headers) and passwords in URLs become `***`. New entries are also pushed to admins through the realtime hub; see [Realtime](realtime.md#server-log-admins).

### GET /admin/files

Read-only listing of the server's data, relative to a virtual root with `/` separators: `repos` (the bare workspace repos) and `mirrors` (their server-side working copies). Query: `path` (default the root).

- 200: `AdminDirectoryDto` `{ "path": string, "entries": AdminFileEntryDto[], "truncated": bool, "workspace": string? }`, folders first, at most 5,000 entries. `AdminFileEntryDto`: `{ "name": string, "path": string, "kind": "Directory" | "File" | "Link", "size": long, "modified": DateTimeOffset, "workspace": string? }`; `workspace` names the workspace a `repos/{id}.git` or `mirrors/{id}` folder belongs to.
- 400: an absolute path, a backslash, a colon, wildcards, or an empty, `.` or `..` segment.
- 404: not a folder under a root, or the path passes through a symbolic link or junction (listed with kind `Link`, never followed), the key ring folder, or an excluded file.

Excluded everywhere (never listed or served): `appsettings*`, `.env*`, DataProtection key files (`key-*.xml`), `*.key`, `*.pem`, `*.pfx`, `*.p12`, `*.jks`, `*.keystore`, `*.kdbx`, SSH keys (`id_rsa*`, `id_ecdsa*`, `id_ed25519*`), `.git-credentials`, `.netrc`, `credentials*`, `secrets.json*`.

### GET /admin/files/content

Query: `path` of a file. 200: `AdminFileContentDto` `{ "path": string, "size": long, "modified": DateTimeOffset, "isBinary": bool, "truncated": bool, "text": string?, "note": string? }`. `text` is the file as UTF-8, at most its first 512 KB (`truncated` then true); null for binary files (a NUL byte in the first 8,000 bytes) and for files in a git object store, whose `note` gives the object's type and size, or says it is a pack file. 400 and 404 as for `/admin/files`.

### GET /admin/files/download

Query: `path` of a file. 200: the file as `application/octet-stream` with a `Content-Disposition` file name (range requests supported). 400 and 404 as for `/admin/files`.

### GET /admin/health

200: `ServerHealthDto` `{ "databaseOk": bool, "databaseLatencyMs": double, "databaseError": string?, "diskFreeBytes": long, "diskTotalBytes": long, "workingSetBytes": long, "gcHeapBytes": long, "gen0Collections": int, "gen1Collections": int, "gen2Collections": int, "threads": int, "threadPoolThreads": int, "cpuSeconds": double, "uptime": TimeSpan, "requestsLastMinute": long, "errorsLastMinute": long, "totalRequests": long, "totalErrors": long, "realtimeConnections": int }`. The database is checked by opening a connection; the disk is the volume of `Storage:ReposPath`; errors are responses with status 500 and up, and requests that threw.

### GET /admin/connections

200: `AdminConnectionDto[]` `{ "connectionId": string, "userId": string, "email": string, "displayName": string?, "connectedAt": DateTimeOffset, "remoteAddress": string?, "workspaces": string[] }`: every open realtime hub connection and the names of the workspaces it joined, ordered by email.

### GET /admin/workspaces/{id}/repo

200: `AdminRepoInfoDto` `{ "workspaceId": Guid, "sizeBytes": long, "mirrorSizeBytes": long, "lastCommitAt": DateTimeOffset?, "branchCount": int, "looseObjects": int, "packs": int }`; `lastCommitAt` is the newest committer time among the branch tips. 404: no such workspace.

### POST /admin/workspaces/{id}/gc

Runs `git gc --quiet` on the workspace's bare repo while holding its write lock (pushes and merges wait). Once started it isn't tied to the request; `Git:GcTimeoutSeconds` (default 300) bounds it.

- 200: `AdminRepoInfoDto` after the gc.
- 404: no such workspace or repo.
- 500: git failed (`detail` has its error output). 504: timed out; git was stopped.

## Git

`GET` and `POST` on `/git/{workspaceId}.git/{**path}`: git smart HTTP, proxied to `git http-backend`. Authentication is HTTP Basic with any username and an access token as the password; members can fetch, Editors and Owners can push within the branch rules. See [Workspaces and git](workspaces.md#the-git-remote).

| Status | When |
| --- | --- |
| 401 | Missing or invalid credentials, with `WWW-Authenticate: Basic realm="PostFree"`. |
| 403 | `Viewers can't push.`; or a refused push from a client that doesn't support git's report-status. Clients that do get 200 with a per-ref `ng` report. |
| 400 | `Malformed push request.` |
| 404 | Not a member. |

Not included in the OpenAPI document.

## Realtime hub

`/hubs/workspace` is a SignalR hub, including its `negotiate` endpoint. It accepts the bearer token in the `Authorization` header or the `access_token` query parameter. Methods and events are in [Realtime](realtime.md).

## Health and OpenAPI

### GET /health

Anonymous. ASP.NET Core health checks, including a database connectivity check: 200 `Healthy` or 503 `Unhealthy`. The Docker image's health check calls it.

### GET /openapi/v1.json

The OpenAPI document of the JSON endpoints. Served only when the server runs in the Development environment.
