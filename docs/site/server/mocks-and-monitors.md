# Hosted mocks and monitors

Both features run on the server from the workspace's [mirror](workspaces.md#mirrors), a working copy of the tip of `main`. They see exactly what has been pushed to `main`: unpushed local changes and other branches are invisible to them.

## Hosted mocks

A hosted mock serves the saved response examples of one collection over HTTP, so other people and systems can call it without the app running.

### Settings

Each collection has its own settings, stored in the `MockSettings` table. A collection without a row is off.

| Field | Default | Meaning |
| --- | --- | --- |
| `enabled` | `false` | The mock answers requests. |
| `isPublic` | `false` | Anyone can call it without signing in. When `false`, callers need a bearer token of a workspace member. |

Editors and Owners read and change them:

```http
GET /workspaces/{workspaceId}/mocks/{collectionId}
PUT /workspaces/{workspaceId}/mocks/{collectionId}
Content-Type: application/json

{ "isPublic": false, "enabled": true }
```

Both return `{ "workspaceId", "collectionId", "isPublic", "enabled" }`. Viewers get 403.

### URL

```text
{server}/mock/{workspaceId}/{collectionId}/{path}
```

Any HTTP method is accepted. `{path}` is matched against the collection's requests, so `GET {server}/mock/{ws}/{col}/users/42` matches a request saved with the URL `{{baseUrl}}/users/:id`.

| Situation | Answer |
| --- | --- |
| Mock not enabled, or no such settings | 404 |
| Private mock, no valid bearer token | 401 |
| Private mock, caller isn't a member | 404 |
| Collection not on `main` | 404 |
| No example matches | 404 with `{"error": "No mock example matches {METHOD} /{path}."}` |
| Match | The example's status, headers and body |

### Matching

Matching is done by `MockMatcher` from `PostFree.Core`, the same code the app's local mock server uses:

1. Only requests in the collection (at any folder depth) that have at least one saved example take part.
2. Each request's URL is reduced to its path: the scheme and host, or a leading `{{variable}}` such as `{{baseUrl}}`, are dropped, and so are the query string and fragment of both sides.
3. The path segments must have the same count. Segments written as `:name` or `{{name}}` match anything; other segments must match literally, ignoring case. Incoming segments are URL-decoded first.
4. Of all matching examples, the best one wins, ranked by: the HTTP method matches the request's method, then more literal segments, then a 2xx status. Ties go to the first one found, walking each folder's own requests before its subfolders.

Two request headers narrow the choice:

| Header | Effect |
| --- | --- |
| `x-mock-response-name` | Only examples with this name (case-insensitive). |
| `x-mock-response-code` | Only examples with this status code. |

The response uses the example's status code, its enabled headers and its body. Collection variables and dynamic variables such as `{{$guid}}` are resolved in the body and header values, fresh for every response. Environments are not used. `Content-Length` and `Transfer-Encoding` headers from the example are not copied.

The matcher for a collection is built once per loaded copy of the workspace and reused until the next push to `main` changes the mirror.

How mocks are set up in the app is described in [Mocks](../user-guide/mocks.md).

## Monitors

Monitors are files in the workspace (`monitors/*.monitor.json`), so they are created and edited in the app and reach the server with a push to `main`. A monitor names a collection, optionally a folder within it and an environment, an interval in minutes (default 60) and whether it is enabled. See [Monitors](../user-guide/monitors.md) and [Workspace files](../workspace-format/files.md).

### Scheduling

The scheduler is a background service in the server process:

- It checks every 30 seconds, starting at server startup.
- For each workspace, it loads the mirror of `main` and looks at each **enabled** monitor.
- A monitor runs when it has never run, or when at least its interval (minimum 1 minute) has passed since the start of its last stored run.
- At most 4 monitor runs execute at a time across the server; run-now requests share these slots.
- A check waits for all the runs it started, so a slow monitor never runs twice at once; ticks missed meanwhile are skipped.
- Each run times out after 5 minutes.

A workspace whose mirror can't be loaded is skipped with a warning in the server log.

### What a run uses

A run executes the monitor's collection or folder with the same runner as the app's collection runner, including scripts and tests, with a fresh cookie jar.

> [!IMPORTANT]
> Secrets never reach the server. The environment's values are the shared values in its file only: secret variables are empty there, so requests that need a secret fail on the server unless the value is moved into a shared variable.

### Results and retention

Every run is stored in `MonitorRuns`, including failures:

- A completed run stores its duration, test totals (`totalTests`, `passedTests`, `failedTests`), the number of request errors (`errors`) and one result per request.
- A run that can't start (for example the monitor's collection or folder no longer exists) or that times out is stored with `errors: 1` and one result carrying the message, such as `Timed out after 5 minutes.` The interval still applies to it.

Each request result has:

| Field | Type | Meaning |
| --- | --- | --- |
| `name` | string | Request name (the monitor's name for a failed run). |
| `status` | int or null | HTTP status, null when there was no response. |
| `ms` | long | Response time in milliseconds. |
| `failedTests` | string[] | Names of the tests that failed. |
| `error` | string or null | Error message, if the request failed. |

The server keeps the newest 100 runs per monitor and deletes older ones after each run. Runs of a monitor removed from the workspace stay until the workspace is deleted.

### API

| Method | Route | Who | Result |
| --- | --- | --- | --- |
| GET | `/workspaces/{id}/monitors/runs?monitorId={monitorId}&take={n}` | Members | Runs, newest first. `monitorId` is optional (all monitors when omitted); `take` defaults to 20 and is clamped to 1..100. |
| POST | `/workspaces/{id}/monitors/{monitorId}/run` | Editors and Owners | Runs the monitor as it is on `main` now, waits for it and returns the stored run. 404 if the monitor isn't on `main`. |

A run looks like this:

```json
{
  "id": "0192f7c0-5b1e-7a42-8c55-2b7e9d1f3a10",
  "workspaceId": "0192f7a4-1c2e-7c3b-9a51-6f2d3e4b5a68",
  "monitorId": "6c1f0e2a-8d4b-4b9e-9a71-3f5e2d1c0b9a",
  "startedAt": "2026-10-27T09:30:00.123+00:00",
  "duration": "00:00:01.2345678",
  "totalTests": 4,
  "passedTests": 3,
  "failedTests": 1,
  "errors": 0,
  "results": [
    { "name": "List users", "status": 200, "ms": 140, "failedTests": [], "error": null },
    { "name": "Get user", "status": 404, "ms": 95, "failedTests": ["Status is 200"], "error": null }
  ]
}
```
