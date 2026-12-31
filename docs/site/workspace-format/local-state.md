# Local state

Some data belongs to one person on one machine and must never be committed or sent to the server: secret values, current values, cookies, unsaved drafts, response history. PostFree keeps it in two places:

- **`<workspace>/.postfree/`**: per-workspace local state, inside the workspace folder but excluded from git.
- **The application data folder**: per-user app state that is not tied to one workspace (settings, dock layout, the server sign-in, the perf log).

## Why .postfree/ is never committed

Three independent guards keep `.postfree/` out of git:

| Guard | Where |
| --- | --- |
| `.postfree/` line in the workspace's root `.gitignore` | Written when the workspace is created, if the file doesn't exist yet. |
| `.postfree/.gitignore` containing `*` | Written when the workspace is opened, if missing. The folder ignores itself even if the root `.gitignore` was edited. |
| `.postfree/` line in `.git/info/exclude` | Added when PostFree creates or clones the repository and checked before every commit it makes, whatever the committed `.gitignore` says. |

Because git never sees these files, they are also never pushed to a PostFree server.

## Files in .postfree/

| Path | Contents | Written |
| --- | --- | --- |
| `open.lock` | Empty; held open while the workspace is open | On open (see [Workspace lock](index.md#workspace-lock)) |
| `.gitignore` | `*` | On open, if missing |
| `state.json` | Active environment, current values, encrypted secret values (including database passwords and SSL key passphrases under the connection's id, message broker passwords under the broker's id, and Proxmox VE passwords and API token secrets under the connection's id), remembered prompt answers, fetched OAuth2 tokens | When any of these change |
| `cookies.json` | The workspace's cookie jar | After cookies change |
| `session.json` | Open tabs with their unsaved drafts and last responses, tree and sidebar state | About 2 s after the last change, and on exit |
| `responses/<request id>/<ticks>.json` | Response history, one file per response | After each send |
| `json-filters/<request id>.txt` | Recent JSONPath filter queries of a request | When a filter query is used |
| `monitor-runs.json` | Results of local monitor runs | After each local run |
| `sql-history.jsonl` | The SQL client's query history: one JSON entry per line (time, connection id, database, SQL, duration, rows, error), newest last, cut back to the newest 500 | After each query run |
| `monitor-prefs.json` | Monitors set to run on the server only | When the setting changes |
| `pulls/<number>.json` | Pull requests of a workspace with no server | When a pull request or comment changes |
| `trash/<guid>/` | Folders deleted by a remote change, being removed in the background | Transient |
| `<file>.bak` | An unreadable `state.json`, `cookies.json` or `session.json` set aside | On open, if the file can't be read; `session.json` also when one of its tabs can't be restored |

Request ids in paths are the request's `id` as 32 hex digits without dashes.

Unless noted otherwise, the JSON files below use the same serializer settings as the workspace files: camelCase names, indented, `null` properties omitted. They are written with a temp file and a rename, so a crash never leaves a truncated file.

### state.json

Per-workspace local values (`LocalState` in `PostFree.Core.Http`).

| Field | Type | Meaning |
| --- | --- | --- |
| `activeEnvironmentId` | GUID | The environment selected in this workspace. |
| `values` | object: environment id → (variable name → value) | Current values: per-machine values that override an environment's shared value. Scripts that change environment variables during a run update these. |
| `secrets` | object: environment id → (variable name → protected token) | Values of secret variables, encrypted (see [How secrets are encrypted](#how-secrets-are-encrypted)). |
| `promptValues` | object: label → answer | Last answers to `{{$prompt}}` variables marked to be remembered. Answers to secret prompts are never stored. |
| `tokens` | object: request, folder or collection id → `{ token, fetchedAt, expiresAt }` | OAuth2 access tokens fetched with **Get new access token**, keyed by the item whose Auth tab fetched them. `token` is protected like a secret; `expiresAt` is null when the token response had no `expires_in`. See [OAuth2](../user-guide/authentication.md#oauth2). |

```json
{
  "activeEnvironmentId": "e427ed4b-a24e-4d5a-913b-10d3dcadc456",
  "values": {
    "e427ed4b-a24e-4d5a-913b-10d3dcadc456": {
      "baseUrl": "http://localhost:5000"
    }
  },
  "secrets": {
    "e427ed4b-a24e-4d5a-913b-10d3dcadc456": {
      "token": "dpapi:AQAAANCMnd8BFdERjHoAwE..."
    }
  },
  "promptValues": {},
  "tokens": {
    "3f0c1a52-7d4e-4b8e-9a51-0c6d2e8f4a17": {
      "token": "dpapi:AQAAANCMnd8BFdERjHoAwE...",
      "fetchedAt": "2026-10-27T10:42:05.1234567+00:00",
      "expiresAt": "2026-10-27T11:41:35.1234567+00:00"
    }
  }
}
```

When a secret can't be encrypted (no keyring available, see below), the save fails as a whole and nothing is written; the app shows "Could not save local state". A secret token that can't be decrypted on this machine (another user, another machine, a missing keyring entry) is kept in the file unchanged. When a secret variable is removed, its keyring entry is deleted after `state.json` no longer refers to it.

### cookies.json

The cookie jar used by requests in this workspace (`CookieJar` in `PostFree.Core.Http`): a JSON array of cookies with `name`, `value`, `domain`, `path`, `expires`, `secure` and `httpOnly`. Expired cookies are dropped on save. Cookies are stored as plain text, not encrypted. See [Cookies](../user-guide/cookies.md).

### session.json

What the window looked like, so it comes back on the next start. Written about 2 seconds after the last change and again on exit. It uses camelCase names, but is not indented and writes `null` values.

| Field | Meaning |
| --- | --- |
| `tabs` | Open tabs, in order (see below). |
| `active` | Index of the selected tab, or `-1`. |
| `expanded` | Ids of the expanded tree nodes. |
| `selected` | Id of the selected tree node. |
| `search` | Sidebar search text. |
| `collection` | The collection shown in the sidebar. |
| `allCollections` | `true` when the sidebar shows all collections. |

Each tab:

| Field | Meaning |
| --- | --- |
| `kind` | `request`, `folder` or `environments`. |
| `id`, `parentId` | The item and its parent folder. |
| `subTab` | Selected sub-tab inside the tab. |
| `draft` | Unsaved edits, as the item's JSON. `null` for tabs without unsaved changes. |
| `baseHash` | A short hash of the saved item the draft was made on. If the saved item differs on restore, it changed in the meantime. |
| `response` | The last response shown in the tab (status, headers, body, timings, test results, console lines, error). `null` when the body is over 256 KB. |
| `grpcTimeoutSeconds` | gRPC tab only. |

These drafts are what keeps unsaved edits across restarts. Drafts of the Variables tab are not saved, because they can hold secret current values in plain text.

### Response history

Every send of a request is recorded in `responses/<request id>/<UTC ticks>.json`, one file per response (`ResponseHistory` in `PostFree.Core.Storage`). The file name is the time as 19-digit UTC ticks, so names sort by time. These files use PascalCase names, no indentation, and write `null` values.

| Field | Meaning |
| --- | --- |
| `At` | When the response was received (UTC). |
| `Method`, `Url` | The request as sent. |
| `Status`, `Reason` | Status code and reason phrase. |
| `ElapsedMs`, `TtfbMs` | Total time and time to first byte. |
| `Size` | Full body size in bytes. |
| `Headers` | Response headers, as `{"Key": ..., "Value": ...}` pairs. |
| `ContentType` | Response content type. |
| `Body` | Up to the first 1 MB of the body: as text if it is valid UTF-8, otherwise Base64. |
| `BodyIsBase64` | `true` when `Body` is Base64. |
| `BodyTruncated` | `true` when the body was over 1 MB. |
| `Request` | The request behind the response: `Headers` and `Body` as sent, with credentials and secret variable values masked, and `Item`, the request as it was in the editor (variables unresolved; `null` when its body is over 1 MB). Missing in files from version 0.9.0 or earlier. |

The newest 25 responses per request are kept by default (Preferences → Requests → Response history limit); older files are deleted when the next response is recorded. See [Response history](../user-guide/response-history.md).

### Other files

- **`json-filters/<request id>.txt`**: up to 10 recent JSONPath filter queries for a request's responses, one per line.
- **`monitor-runs.json`**: an object of monitor id → list of runs, newest first, at most 50 per monitor. Each run has its start time, duration, test counts and per-request results. Only runs made by the desktop app are here; see [Monitors](../user-guide/monitors.md).
- **`monitor-prefs.json`**: an array of ids of monitors set to run on the server only. The setting only applies while the workspace is linked to a server.
- **`pulls/<number>.json`**: pull requests of a workspace that has no server, one file per pull request (`LocalPullRequests` in `PostFree.Core.Git`), holding `pull` (number, title, description, source and target branch, author from the local git identity, state, timestamps, merge details) and its `comments`. They are uploaded when the workspace is published to a server; the local copies then stay in the folder but are no longer shown. See [Pull requests](../user-guide/pull-requests.md).
- **`trash/`**: when a teammate deletes a folder, the app moves the local directory here (one fast rename) and deletes it in the background. If the app exits mid-delete, the leftover stays here until removed by hand.
- **`*.bak`**: if `state.json`, `cookies.json` or `session.json` can't be parsed when the workspace opens, the file is renamed to `<name>.bak`, a fresh empty one is used, and the app shows a notice. A broken local file never prevents opening a workspace.

### Clearing local data

Preferences → Data has actions for the open workspace: clear the response history (deletes `responses/`), clear the cookies, and discard all drafts. See [Preferences](../user-guide/preferences.md). Deleting the whole `.postfree/` folder while the workspace is closed is also safe: it loses only this machine's local state.

## How secrets are encrypted

Secret environment values in `state.json` and the server sign-in in `session.bin` are protected with the operating system's keyring (`SecretProtector` in `PostFree.Core.Http`). What is written to the file is a token:

| OS | Token on disk | Where the secret is |
| --- | --- | --- |
| Windows | `dpapi:<base64>` | In the token itself, encrypted with DPAPI for the current user. |
| macOS | `keyring:<id>` | In the login Keychain, as a generic password with service `PostFree` and account `<id>`, through the `security` tool. |
| Linux | `keyring:<id>` | In the Secret Service (libsecret), with attributes `service=PostFree` and `account=<id>`, through `secret-tool`. |

Details:

- On macOS the value is passed to `security` on standard input, so it never appears on a command line.
- If no keyring is available (for example `secret-tool` is not installed on Linux), saving a secret fails with an error. PostFree never falls back to writing the secret as plain text.
- A token can only be decrypted by the same user on the same machine. Copying `.postfree/` to another machine does not carry secrets over; they show as unreadable there and are kept as they are.
- Plain-text secret values written by older builds are read as they are and encrypted on the next save.

## Application data

App-level files live in a folder named `PostFree` under the .NET `ApplicationData` folder: `%APPDATA%\PostFree` on Windows, and `~/.config/PostFree` on Linux (or under `$XDG_CONFIG_HOME` when it is set). Up to version 0.8.0 it was named `PostFree.Avalonia`; the first start after the update renames it, so existing settings carry over. The `POSTFREE_APPDATA` environment variable replaces the whole path; the tests use it so they never touch real settings.

Preferences → Data shows the folder, with a button to open it. The Windows uninstaller leaves it in place.

| File | Contents |
| --- | --- |
| `settings.json` | App settings and preferences (below). A file that can't be read at startup is kept as `settings.json.bak` when the settings are next saved. |
| `layout.json` | Dock layout of the tool panes. Open documents are restored from each workspace's `session.json` instead. |
| `session.bin` | The server sign-in: server URL, refresh token and last known profile, as one [protected token](#how-secrets-are-encrypted). Deleted on sign-out. |
| `perf.log` | Timing log, written only with `--perf` (and stall lines in debug builds). See [Performance](../developer/performance.md). `POSTFREE_PERF_LOG` redirects it. |
| `plugins/` | Installed [plugins](../user-guide/plugins.md): `plugins/<id>/<version>/` each plugin, `plugins/.data/<id>/` its private data (kept across updates and uninstall), `plugins/state.json` enabled state and pending operations, `plugins/.staging/` folders on their way in or out. Created by the first install. Plugins are never loaded from a workspace. |

### settings.json

Written on a background thread with a temp file and a rename, and flushed on exit. If the file can't be read, the app starts with default settings. Names are camelCase and the file is indented.

| Field | Meaning | Default |
| --- | --- | --- |
| `recentWorkspaces` | Recently opened workspace folders, most recent first, at most 10. | `[]` |
| `recentCommands` | Commands last run from the command palette, most recent first. | `[]` |
| `theme` | `System`, `Light` or `Dark`. | `System` |
| `window` | Main window position, size and maximized state. | `null` |
| `splits` | Splitter positions by key. | `{}` |
| `density` | `Compact` or `Comfortable`. | `Compact` |
| `sidebarSections` | Expanded state and height of the sidebar sections (Environments, History, Monitors). | `{}` |
| `sidebarFollowsTab` | Switching to a tab from another collection switches the sidebar to that collection. | `true` |
| `requestLayout` | `Stacked` (response below) or `SideBySide`. | `Stacked` |
| `diffInline` | Diff views show one column instead of side by side. | `false` |
| `preferences` | Values from the Preferences window: editor and interface fonts, indentation, line wrapping, HTTP and proxy options, response history limit, scripting options, and keyboard overrides (`keyOverrides`, action → key gesture). | |
| `serverUrl` | Collaboration server URL. | `http://localhost:8080` |
| `gitName`, `gitEmail` | Commit author used when not signed in to a server. | Empty: `user.name` and `user.email` from your git config, else the OS user name and `<user>@localhost` |
| `serverWorkspaces` | Local workspace folder → server workspace id, for workspaces opened from or published to a server. | `{}` |

See [Preferences](../user-guide/preferences.md), [Themes](../user-guide/themes.md) and [Keyboard shortcuts](../user-guide/keyboard-shortcuts.md) for what these settings do.
