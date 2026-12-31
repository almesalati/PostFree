# Command palette and quick open

One overlay serves four searches: quick open (requests, hosts, database connections, message brokers and playbooks), the command palette, the environment switcher and the collection switcher. It opens over the toolbar's **Go to…** box, so on a wide window it appears where you were looking, and it stays inside a narrow one.

## Opening it

| Mode | How to open | Placeholder |
| --- | --- | --- |
| Quick open | `Ctrl+P`, View > Quick open…, or the toolbar's **Go to…** box | `Search requests, hosts and databases…` (type `>` for commands) |
| Command palette | `Ctrl+Shift+P`, View > Command palette…, or type `>` in quick open | `Run a command…` |
| Switch environment | `Ctrl+E`, Workspace > Switch environment…, or the environment name in the status bar | `Switch environment…` |
| Switch collection | Workspace > Switch collection… | `Switch collection…` |

On macOS, `Ctrl` in these shortcuts is `Cmd`. All of them can be rebound (see [Keyboard shortcuts](keyboard-shortcuts.md)).

**Pinned first.** With nothing typed, quick open lists what you pinned (connections, brokers, playbooks; marked `Pinned ·`) and your favourite hosts first, then your open tabs, then the rest. While you type, a pinned item ranks ahead of an equally good match. The environment switcher lists pinned environments first.

## Pinning

**Pin to top** in the right-click menu of an environment (sidebar), a message broker, a database connection or a playbook puts it at the top of its pane (the environments section, the brokers list, a **Pinned** section in the Databases and Ansible panes); it stays in its folder too. **Unpin** takes it off. Pins are yours: they are kept on this computer (`.postfree/state.json`), not in the workspace files, so they aren't shared through git. A playbook is pinned by its path: renaming or moving it unpins it.

## Keys

| Key | Action |
| --- | --- |
| `Up` / `Down` | Move the selection |
| `Page Up` / `Page Down` | Move by 10 rows |
| `Enter` | Open the request, run the command, or switch |
| `Ctrl+Enter` (`Cmd+Enter` on macOS) | Quick open only: open the request and send it |
| `Esc` | Close |

Clicking a row does the same as `Enter` (with `Ctrl`/`Cmd` held, the same as `Ctrl+Enter`). Clicking outside the overlay closes it. The footer shows the keys for the current mode and how many results there are. `Ctrl+Enter` here is fixed and isn't rebindable.

## Quick open

Searches every request in the workspace by name, by method plus name (for example `post users`), and by URL. Each row shows the method badge (`GET`, `POST`, `DEL`, … or `WS`, `GQL`, `gRPC`), the name, the folder path and the URL.

The workspace's hosts (badge `SSH`, or `RDP` for a remote-desktop-only host) and database connections (`SQL`) are listed after the requests and match by name and address. `Enter` on a host connects it as a double-click in the Hosts pane does (a terminal, or remote desktop); on a database connection it opens a new query tab.

With an empty query the list shows your open tabs first, most recently used first, then every other request in tree order. Results are capped at 500.

Type `>` at the start of the query to switch to commands; the rest of the query searches commands.

![Quick open listing requests that match the typed text, with method, folder and URL](../images/user-guide/quick-open.png)

## Ranking

Matching is case-insensitive and fuzzy: the query's characters must appear in order, not necessarily next to each other.

- A plain substring match beats a scattered one. It scores higher the longer the query, and higher again when it starts the text or starts a word.
- In a scattered match, consecutive characters and characters at word starts (after a space or punctuation, or a lowercase-to-uppercase change) score higher, and an early first match helps.
- Quick open takes the best of the three fields; a match on the name alone gets a bonus over one that needed the method or the URL.

## Command palette

The palette lists the same commands as the menus, with their menu path (for example `Workspace › Branches`) and current shortcut. Commands that only make sense inside a text editor (Undo, Redo, Cut, Copy, Paste, Select all) and tab-stepping (Next tab, Previous tab, Go to tab 1…9) are left out. Server administration… appears only for server administrators. The entries of File > Open recent appear as individual commands.

Recently run commands are remembered (up to 8): with an empty query they come first, labelled `Recent ·`, then the rest in menu order. With a query, recency only breaks ties between equally good matches. Commands run from menus and shortcuts count as well as those run from the palette. The list is saved in `settings.json` (`recentCommands`).

![The command palette listing the commands that match the typed text, with their menu path](../images/user-guide/command-palette.png)

### Commands

| Menu path | Command | Default shortcut |
| --- | --- | --- |
| File › New | HTTP request | `Ctrl+N` |
| File › New | GraphQL request | |
| File › New | WebSocket | |
| File › New | gRPC request | |
| File › New | Server-sent events (SSE) | |
| File › New | Socket.IO | |
| File › New | MQTT | |
| File › New | Collection | `Ctrl+Shift+N` |
| File › New | Folder | |
| File › New | Environment | |
| File | New workspace… | |
| File | Open workspace folder… | |
| File › Open recent | (each recent workspace) | |
| File | Server workspaces… | |
| File | Import… (Postman, Insomnia, OpenAPI, cURL) | |
| File | Save | `Ctrl+S` |
| File | Save all | `Ctrl+Alt+S` |
| File | Unsaved changes… | `Ctrl+Alt+U` |
| File | Close tab | `Ctrl+W` |
| File | Close all tabs | |
| File | Reopen closed tab | `Ctrl+Shift+T` |
| File | Preferences… | `Ctrl+,` |
| File | Exit | |
| Edit | Find in sidebar | `Ctrl+Shift+F` |
| View | Command palette… | `Ctrl+Shift+P` |
| View | Quick open… | `Ctrl+P` |
| View › Panels | Sidebar | `Ctrl+B` |
| View › Panels | Console | |
| View › Panels | Source control | `Ctrl+Alt+G` |
| View › Theme | System, Light, Dark | |
| View › Density | Compact, Comfortable | |
| View | Request beside response | `Ctrl+Alt+L` |
| View | Zoom in | `Ctrl+=` |
| View | Zoom out | `Ctrl+-` |
| View | Reset zoom | `Ctrl+0` |
| View | Reset layout | |
| Request | Send | `Ctrl+Enter` |
| Request | Duplicate | |
| Request | Copy URL | |
| Request | Reveal in sidebar | |
| Request | Pin tab | |
| Request | Run collection… | |
| Request | Request history… | |
| Request | Compare with… | |
| Request | Blame | |
| Workspace | Home | `Alt+Home` |
| Workspace | Switch environment… | `Ctrl+E` |
| Workspace | Switch collection… | |
| Workspace | Next collection | `Ctrl+Alt+Down` |
| Workspace | Previous collection | `Ctrl+Alt+Up` |
| Workspace | Sidebar follows the active tab | |
| Workspace | Only this collection's tabs | |
| Workspace | Variables and environments | |
| Workspace | Cookies… | |
| Workspace | Mocks… | |
| Workspace | Monitors… | |
| Workspace | Sync | `Ctrl+Shift+S` |
| Workspace | History… | |
| Workspace | Source control | |
| Workspace › Branches | Switch branch… | `Ctrl+Alt+B` |
| Workspace › Branches | New branch… | `Ctrl+Shift+B` |
| Workspace | Pull requests… | `Ctrl+Shift+R` |
| Workspace | New pull request… | |
| Workspace | Commit… | |
| Workspace | Uncommitted changes… | |
| Workspace | Compare branches… | |
| Workspace | Server workspaces… | |
| Workspace | Server administration… | (administrators only) |
| Workspace | Sign in… | |
| Workspace | Sign out | |
| Tools | Extensions… | |
| Help | Keyboard shortcuts | `F1`, `Ctrl+/` |
| Help | About PostFree | |

The palette shows the shortcuts as currently bound, so a rebound shortcut appears with its new keys. On macOS, Preferences… is in the application menu rather than the File menu, but the palette still lists it.

## Switch environment

Lists the workspace's environments with their variable count; the active one is marked `active`. `Enter` makes the selected environment active. See [Variables](variables.md).

## Switch collection

Lists the collections with their request counts, plus **All collections** (show every collection in the sidebar). `Enter` switches the sidebar to that collection.
