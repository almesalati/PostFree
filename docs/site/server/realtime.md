# Realtime

The realtime hub lets open apps see each other: who is in a workspace and what they're viewing, item edits as they are saved, and notifications when branches, pushes or pull requests change on the server. It is a relay only. Nothing sent through it is stored; every app still commits and syncs through git, which stays the source of truth.

The method and event names are shared by server and clients in `WorkspaceHubContract` (`PostFree.Core.Server`), and `RealtimeClient` in the same namespace is the .NET client the app uses.

## Connecting

| Item | Details |
| --- | --- |
| Hub URL | `{server}/hubs/workspace` (ASP.NET Core SignalR, JSON protocol) |
| Authentication | An Identity bearer access token, either as `Authorization: Bearer <token>` or as the `access_token` query parameter. The query parameter is accepted only on paths under `/hubs`, for clients such as browsers that can't set headers on WebSockets. |
| Anonymous | Refused (401). |
| Disabled or deleted account | Refused, and existing connections of an account are closed when an admin disables or deletes it. |
| Maximum message size | 1 MB per message from the client, so whole item files fit. |

While the server is shutting down, it answers new requests to `/hubs` with 503. `RealtimeClient` reconnects automatically and, after a reconnect, joins its workspace again and restores its presence, because a new connection has no group membership or presence on the server.

## Groups and permissions

Each workspace has one SignalR group, `ws:{workspaceId}`. A connection joins it with `JoinWorkspace`; all workspace events go to that group.

The caller's role is looked up on every hub call, so removed members and demoted editors are cut off immediately:

| Calls | Minimum role | Other requirements |
| --- | --- | --- |
| `JoinWorkspace` | `Viewer` | |
| `LeaveWorkspace` | none | |
| `SetPresence` | none | The connection must have joined the workspace. |
| `ItemChanged`, `ItemDeleted`, `ItemMoved` | `Editor` | Joined, and every path must be a valid item path. |

Failures are thrown as hub errors with these messages: `Workspace not found.` (not a member, or no such workspace), `Viewers can't edit this workspace.`, `Join the workspace first.` and `Invalid item path '{path}'.`

### Item paths

Item paths are workspace-relative with forward slashes. A valid path is either `workspace.json`, or a path of at most 1,024 characters that:

- starts with `collections/`, `environments/` or `monitors/`;
- contains no `\`, `:` or NUL characters;
- has no empty, `.` or `..` segments.

## Methods (client to server)

| Method | Arguments | Returns | Effect |
| --- | --- | --- | --- |
| `JoinWorkspace` | `workspaceId: Guid` | `PresenceDto[]`: everyone present in the workspace, including the caller | Adds the connection to the group, records its presence with no item, and sends `PresenceChanged` to the others. |
| `LeaveWorkspace` | `workspaceId: Guid` | nothing | Removes the connection from the group and its presence, and sends `PresenceChanged` with `online: false` to the group. |
| `SetPresence` | `workspaceId: Guid`, `itemId: Guid?` | nothing | Sets what this connection is viewing (`null`: nothing) and sends `PresenceChanged` to the others. |
| `ItemChanged` | `workspaceId: Guid`, `relativePath: string`, `json: string` | nothing | Relays `ItemChanged` to the others in the group. `json` is the item file's full content. |
| `ItemDeleted` | `workspaceId: Guid`, `relativePath: string` | nothing | Relays `ItemDeleted` to the others. |
| `ItemMoved` | `workspaceId: Guid`, `oldPath: string`, `newPath: string` | nothing | Relays `ItemMoved` to the others. |

The server doesn't look into `json`; receivers validate it before writing anything.

## Events (server to client)

| Event | Payload | Sent to | When |
| --- | --- | --- | --- |
| `PresenceChanged` | `PresenceDto` | Others in the group; the whole group on leave and disconnect | A connection joined, left, disconnected or changed what it views. |
| `ItemChanged` | `ItemChangedDto` | Others in the group | An editor saved an item. |
| `ItemDeleted` | `ItemDeletedDto` | Others in the group | An editor deleted an item. |
| `ItemMoved` | `ItemMovedDto` | Others in the group | An editor moved or renamed an item. |
| `Pushed` | `PushedDto` | The whole group, pusher included | A git push moved or created a branch (one event per branch), or a pull request merge moved its target. |
| `BranchesChanged` | `BranchesChangedDto` | The whole group | A branch was created, moved, deleted or merged into on the server. |
| `PullRequestChanged` | `PullRequestDto` | The whole group | A pull request was created, edited, commented on, merged, closed or reopened. |

When a connection drops, the server removes its presence in every workspace it had joined and sends `PresenceChanged` with `online: false` to each of those groups.

## Payloads

Property names are camelCase; GUIDs are strings; enums are strings.

| Type | Fields |
| --- | --- |
| `PresenceDto` | `workspaceId: Guid`, `userId: string`, `displayName: string` (the display name, else the email, else the user id), `itemId: Guid?`, `connectionId: string`, `online: bool` (default `true`; `false` means that connection left) |
| `ItemChangedDto` | `workspaceId: Guid`, `relativePath: string`, `json: string`, `userId: string` |
| `ItemDeletedDto` | `workspaceId: Guid`, `relativePath: string`, `userId: string` |
| `ItemMovedDto` | `workspaceId: Guid`, `oldPath: string`, `newPath: string`, `userId: string` |
| `PushedDto` | `workspaceId: Guid`, `sha: string` (the branch's new tip), `userId: string`, `branch: string` |
| `BranchesChangedDto` | `workspaceId: Guid`, `userId: string` |
| `PullRequestDto` | See the [REST API reference](rest-api.md#pull-requests). |

Presence is per connection: one user with two apps open appears twice, with different `connectionId` values.

## Server log (admins)

Server admins can watch the server log on the same hub:

| Method | Effect |
| --- | --- |
| `WatchServerLog` | Admins only (else the hub error `Admins only.`): adds the connection to the `admin:logs` group. |
| `UnwatchServerLog` | Leaves the group. Disconnecting does too. |

The group receives `ServerLog` events whose payload is a `ServerLogEntryDto[]` batch, oldest first, at most about four batches a second (see [GET /admin/logs](rest-api.md#get-adminlogs) for the entry and how secrets are masked). Entries logged while the connection was down aren't replayed: fetch them with `GET /admin/logs?afterId=` (`RealtimeClient` re-watches after a reconnect and raises `Reconnected`). Losing the admin role closes the user's hub connections, which ends the watch.

## Example

```csharp
await using var hub = new RealtimeClient(new Uri("https://postfree.example.com/"),
    async () => await client.GetAccessTokenAsync());
hub.PresenceChanged += p => Console.WriteLine($"{p.DisplayName} online={p.Online} item={p.ItemId}");
hub.Pushed += e => Console.WriteLine($"{e.Branch} is now at {e.Sha}");

await hub.StartAsync();
var present = await hub.JoinAsync(workspaceId);
await hub.SetPresenceAsync(requestId);
```

Events fire on a SignalR thread; UI clients must marshal them to their UI thread.

## Limits

> [!NOTE]
> Presence and connections are tracked in the server's memory and there is no SignalR backplane, so realtime works on a single server instance.

Messages are not queued: an app that is offline misses the edits made meanwhile and catches up through git sync. How the app uses the hub is described in [Collaboration](../user-guide/collaboration.md#realtime-collaboration).
