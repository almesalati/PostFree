# Preferences

Open the Preferences window with File > Preferences… (`Ctrl+,`; on macOS `Cmd+,` and the application menu), the settings button on the toolbar, or the command palette. It is one window with twelve pages: General, Fonts and editor, Requests, Git, MCP server, Proxy, Data, Themes, Scripting, SQL, Keyboard and About.

Every change applies immediately (to the open workspace, every window and every editor) and is saved about half a second after your last edit. There is no OK or Apply button. Some number and text fields apply when you leave the field, so a value isn't cut off while you type it.

**Search settings** at the top of the page list finds a setting by its name, description or page. Pick a result with the arrow keys and `Enter`, or click it, to open its page with the setting in view and focused. The SQL options, the keyboard shortcuts and plugin pages are found by page name only.

## General

![The General page of Preferences](../images/user-guide/preferences-general.png)

| Setting | What it does | Default |
| --- | --- | --- |
| Bulk editor for headers | Header tables open as `key: value` text instead of rows. | Off |
| Reveal passwords | Shows auth passwords, client secrets and secret variable values in clear. | Off |
| Response beside the request | Request tabs show the response on the right instead of below. Same as View > Request beside response (`Ctrl+Alt+L`). | Off |
| Sidebar follows the active tab | Switching to a tab from another collection switches the sidebar to that collection. Same as Workspace > Sidebar follows the active tab. | On |
| Only this collection's tabs | Tabs show the requests and folders of the collection picked in the sidebar, plus tabs that belong to no collection. Other collections' tabs stay open and come back with their collection. Same as Workspace > Only this collection's tabs. | Off |
| Collections as boxes | The workspace's Home page shows its collections as boxes instead of a list. | Off |
| Reopen the last workspace at startup | Off: PostFree starts on the workspaces home, the list of your workspaces. A workspace folder given on the command line opens either way. | On |
| Sidebar history entries | Sent requests listed in the sidebar's [History section](workspaces.md#environments-history-and-monitors-sections). Range 10 to 200. A lower value drops the oldest entries at once; a higher one fills up with your next sends. | 50 |
| Autocomplete delay (ms) | How long to wait before code completion opens while typing in scripts and gRPC messages. `Ctrl+Space` opens it at once. Range 0 to 5000. | 300 |

## Fonts and editor

### Font

| Setting | What it does | Default |
| --- | --- | --- |
| Interface font | Font for menus, buttons, lists and dialogs. | Default (JetBrains Mono, bundled) |
| Interface font size | `Default` follows the density (13 px compact, 14 px comfortable); or 11 to 18 px. | Default |
| Editor font | Font for code: bodies, scripts, responses, the URL and key-value cells. The picker offers monospace fonts only. | Default (JetBrains Mono, bundled) |
| Ligatures | JetBrains Mono joins sequences such as `=>`, `!=` and `<=` into one glyph. Off, every character shows as typed. | Off |
| Editor font size | 10 to 24 px. | 13 px |

See [Themes and density](themes.md#fonts) for how the font picker and fallback work.

### Editor

| Setting | What it does | Default |
| --- | --- | --- |
| Indent with tabs | Tab inserts a tab character; off, it inserts spaces. | Off |
| Indent size | 1, 2, 3, 4 or 8. | 2 |
| Wrap lines | Long lines wrap in every editor; an editor's own Word wrap toggle still wins. | Off |
| Line numbers | Code editors show line numbers. A few small editors never do. | On |
| Close brackets and quotes | Typing `{`, `[`, `(` or `"` in a JSON or JavaScript editor adds the closing one. | On |

## Requests

| Setting | What it does | Default |
| --- | --- | --- |
| Validate certificates | Off: self-signed and expired TLS certificates are accepted (HTTP, WebSocket, gRPC). | On |
| Follow redirects | Follow HTTP redirects. | On |
| Maximum redirects | Redirects followed before giving up (1 to 100). Disabled when Follow redirects is off. | 10 |
| Request timeout (ms) | `0` means no timeout. A gRPC request with its own deadline uses that. | 0 |
| Preferred HTTP version | `Default`, `HTTP/1.1`, `HTTP/2` or `HTTP/3`. HTTP/2 and HTTP/3 fall back to an older version when the server doesn't offer them. | Default |
| User-Agent | The `User-Agent` of HTTP, SSE and Socket.IO requests that don't set that header. Empty: `PostFree/1.0`. Only printable ASCII characters are kept. | Empty |
| Send no-cache | Adds `Cache-Control: no-cache` to HTTP requests that don't set `Cache-Control`, so caches on the way ask the server again. | Off |
| Format responses up to (MB) | Larger bodies are shown raw until you choose **Format anyway**. Range 1 to 10; applies to the next response. High values can make big responses slower to show. | 2 |
| Response history limit | Saved responses kept per request (on this machine, in `.postfree/`). Range 1 to 1000. See [Response history](response-history.md). | 25 |

## Git

| Setting | What it does | Default |
| --- | --- | --- |
| Commit changes automatically | Every saved change is committed after the commit delay. Off: changes stay uncommitted in the workspace folder until you commit them from Workspace > Commit…, and switching branches, merging or syncing asks first. Applies to the open workspace at once; turning it on commits what is pending. See [Git](git.md#auto-commit). | On |
| Commit delay (seconds) | Quiet time after your last change before it is committed. Changes made meanwhile share one commit. Range 1 to 600; applies from the next change. Closing the workspace always commits right away. | 2 |
| Sync with the server every (seconds) | How often a workspace linked to a server syncs while you are signed in. `0` turns the timer off: it still syncs when you press Sync, open the workspace, sign in, or a teammate pushes. Otherwise 15 to 86400. See [When sync runs](git.md#when-sync-runs). | 60 |
| Commit author name | The name on commits made while signed out. Signed in to a server, your account's display name is used. | `user.name` from your git config, else your OS user name |
| Commit author email | The email on commits made while signed out. Signed in, your account's email is used. | `user.email` from your git config, else `<user name>@localhost` |

## MCP server

| Setting | What it does | Default |
| --- | --- | --- |
| Allow MCP clients | Runs an MCP server on `http://localhost:<port>/mcp/` that lets clients read the open workspace, create requests, collections and environments, send requests and run collections. See [MCP server](mcp.md). | Off |
| Full access | Adds the tools that edit, move, delete and import, set variables, and query and change databases. A change to a database [always asks you first](mcp.md#changes-to-a-database). | Off |
| Ask before sending or deleting | You are asked before a client sends, syncs or deletes anything: in the client if it can show questions, else in PostFree. See [Ask before sending or deleting](mcp.md#ask-before-sending-or-deleting). | On |
| Port | The port it listens on. The hint under it shows whether it is running. | 47615 |
| Access token | **New token…** replaces the token. The clients you set up stop working until you remove PostFree from them and add it again. | |
| Add to a client | Pick your client: **Copy** puts the command or config entry that adds PostFree to it, with the URL and token, on the clipboard. | |

## Proxy

| Setting | What it does | Default |
| --- | --- | --- |
| Mode | `System` uses the operating system's proxy settings; `None` connects directly; `Manual` uses the addresses below. | System |
| HTTP proxy | For `http://` and `ws://` requests. Empty: direct. | Empty |
| HTTPS proxy | For `https://` and `wss://` requests and gRPC. Empty: direct. | Empty |
| No proxy for | Comma-separated hosts that connect directly; `*.internal` matches a domain and its subdomains. | `localhost,127.0.0.1,::1` |

The three address fields are enabled only in `Manual` mode. A proxy address is `host:port` (`proxy.local:8080`), `[ipv6]:port`, or a URL with scheme `http`, `https`, `socks4`, `socks4a` or `socks5` and no path (`http://proxy.local:8080`). An invalid value shows an error under the field and isn't saved until it is valid.

## Data

### Preferences

| Item | What it does |
| --- | --- |
| Settings folder | Shows the folder path; **Open folder** opens it in the file manager. |
| Export / import | **Export…** saves every value on these pages (Keyboard included) as one JSON file (`postfree-preferences.json` by default). **Import…** loads such a file and replaces them all; sections missing from the file get their defaults. |
| Reset | **Reset all…** puts every value an export holds back to its default, keyboard shortcuts and the MCP server included, after a confirmation. Turning the MCP server on again makes a new token. |

Export, import and reset cover the Preferences pages only. Theme, density, request layout, sidebar-follows-tab, the commit author, recent workspaces and window layout are not included.

### Open workspace

These act on the open workspace's local data. Without a workspace the section says `Open a workspace to clear its local data.`

| Item | What it does |
| --- | --- |
| Response history | **Clear…** deletes every saved response of every request (`.postfree/responses`), after a confirmation. Can't be undone. |
| Cookies | **Clear…** deletes every cookie in the workspace's cookie jar (`.postfree/cookies.json`), after a confirmation. See [Cookies](cookies.md). |
| Drafts | **Discard…** reverts unsaved edits in open tabs (kept between sessions in `.postfree/session.json`); it asks first. |

## Themes

| Setting | What it does | Default |
| --- | --- | --- |
| Theme | `System`, `Light` or `Dark`, shown as previews. Same as View > Theme. | System |
| Density | `Compact`: 28 px rows and 13 px text. `Comfortable`: larger controls and 14 px text. Same as View > Density. | Compact |

See [Themes and density](themes.md).

## Scripting

These limits apply to pre-request and post-response scripts. See [Scripts](scripts.md).

| Setting | What it does | Default |
| --- | --- | --- |
| Script timeout (ms) | A script running longer is stopped. Range 100 to 600000. | 10000 |
| Memory limit (MB) | A script allocating more is stopped. Range 16 to 4096. | 256 |
| Recursion limit | Deepest call stack a script may build. Range 16 to 10000. | 256 |
| Allow pf.sendRequest | Scripts may send their own HTTP requests. | On |
| Allow files outside the workspace | Scripts may upload files from anywhere on this computer, not just the workspace folder. Secrets, `.git` and app data stay off limits. See [Files from scripts](pf-api.md#files-from-scripts). | Off |
| Scripts update initial values | `pf.environment.set` also writes the shared initial value (committed with the workspace), adding the variable when the environment lacks it. Secret variables are never written. See [Initial and current values](variables.md#initial-and-current-values). | Off |
| Strict mode | Run scripts as `"use strict"` JavaScript (undeclared variables are errors). | Off |

Number fields are clamped to their range: a value outside it is stored as the nearest limit.

## SQL

The SQL client's settings, such as the text shown for NULL, the date format and autocomplete. See [Databases](databases.md#preferences).

## Keyboard

The Keyboard page lists every shortcut by area (the same list as the [Keyboard shortcuts](keyboard-shortcuts.md) cheat sheet) with its current keys.

| Control | What it does |
| --- | --- |
| Search by action, key or area | Filters the list. `Cmd+` works as a search term too. |
| Record | Click, then press the new key combination. `Esc` cancels. While recording the keycap shows `Press keys…`. Click Record again to stop. |
| Reset (arrow icon) | Puts that shortcut back to its default keys. Enabled only when it has been changed. |
| Reset all | Puts every shortcut back to its default keys, after a confirmation. |

Rules:

- Shortcuts handled by a control or a key pattern (for example `Ctrl+1…9`, `Ctrl+Tab`, `Alt+Up / Alt+Down`, `Ctrl+Space`, type-to-jump in the sidebar) are listed but can't be rebound; their Record button is disabled.
- A plain key that types text (a letter, digit, punctuation, `Space`, `Tab` or `Backspace`) needs `Ctrl` or `Alt`: the row says `Add Ctrl or Alt: a plain key would fire while typing.` and keeps recording. Keys like `F5` or `Del` need no modifier.
- Recording the default keys again removes the override.
- On macOS, press `Cmd` where the list says `Ctrl`; recorded keys are stored as `Ctrl` and shown as `Cmd`.

### Conflicts

Two shortcuts conflict when they share a key combination and can fire together: they are in the same area, or one of them is a window-level shortcut (the Tabs, Navigation, Workspace, View and Drafts areas), which fires wherever focus is. The app's own overlapping defaults (for example the request's `Ctrl+S` shadowing the window's Save) are not reported; only clashes involving a shortcut you changed are.

- Recording a combination that clashes doesn't save it. The row shows `Also used by <action> (<area>).` with **Use anyway** (save it) and **Discard**.
- Saved clashes appear in a **Conflicting shortcuts** banner at the top (`Only one of each pair fires. Record other keys or reset one of them.`) and on each affected row.

Changes apply at once to menus, tooltips, key bindings and the cheat sheet. Overrides are stored in `settings.json` under `preferences.keyOverrides`, keyed by the action name (for example `"Sync workspace": "Ctrl+Alt+Y"`).

## About

The version, links to this documentation, the source code and the issue tracker, and the licenses. **Help > About PostFree** opens it too.

## Where settings are stored

All app settings are in one file, `settings.json`, in the settings folder (shown on the Data page):

| OS | Settings folder |
| --- | --- |
| Windows | `%APPDATA%\PostFree` |
| macOS, Linux | `PostFree` under the user's application data folder as .NET reports it (on Linux `~/.config/PostFree` unless `XDG_CONFIG_HOME` points elsewhere) |

The exact path is shown on the Data page. The `POSTFREE_APPDATA` environment variable replaces the folder (useful for running a second, separate profile).

Besides the Preferences values (under `preferences`), the file holds the theme, density, request layout, sidebar-follows-tab, the diff view's inline mode, window size and position, split and sidebar section sizes, recent workspaces, recent commands, the server URL, the commit name and email used when signed out (`gitName`, `gitEmail`), and which local folders are linked to which server workspaces. If the file can't be read the app starts with defaults.

The folder also holds the dock layout, the server sign-in and, under `plugins`, installed [plugins](plugins.md) and their data. A plugin's Preferences page stores its own values, normally in that plugin's data folder and not in `settings.json`, so **Export…** doesn't include them.

Per-workspace local state (active environment, secrets, cookies, drafts, response history) is not here: it lives in the workspace's `.postfree/` folder. See [Local state](../workspace-format/local-state.md).
