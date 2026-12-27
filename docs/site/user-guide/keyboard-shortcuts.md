# Keyboard shortcuts

Every shortcut in PostFree comes from one registry, so menus, tooltips, the command palette, the cheat sheet and Preferences always show the same keys.

- **Cheat sheet**: press `F1` or `Ctrl+/` (Help > Keyboard shortcuts) for a window listing every shortcut by area, with a filter (`Filter by action, key or area`). `Esc` closes it. It shows your current keys, including any you have rebound.
- **Rebinding**: Preferences > Keyboard. Shortcuts marked "fixed" below are handled by a control or a key pattern and can't be rebound. See [Preferences](preferences.md#keyboard).

## macOS

The registry writes `Ctrl`; on macOS every `Ctrl` shortcut uses `Cmd` instead and is displayed as `Cmd` (for example `Cmd+Shift+P`). The exception is `Ctrl+Space` (suggestions), which stays on the physical `Ctrl` key because `Cmd+Space` is Spotlight. `Alt` is the Option key.

## Tabs

Window-level: these work wherever focus is.

| Keys | Action |
| --- | --- |
| `Ctrl+N` | New HTTP request |
| `Ctrl+Shift+N` | New collection |
| `Ctrl+S` | Save |
| `Ctrl+Enter` | Send request / connect / invoke |
| `Ctrl+W` | Close tab |
| `Ctrl+Shift+T` | Reopen closed tab |
| `Ctrl+Tab` | Next tab (most recently used), fixed |
| `Ctrl+Shift+Tab` | Previous tab (most recently used), fixed |
| `Ctrl+PageDown` | Next tab in tab order (wraps around) |
| `Ctrl+PageUp` | Previous tab in tab order (wraps around) |
| `Ctrl+1…9` | Go to tab 1…9 (`Ctrl+9` is the last tab), fixed |

## Navigation

Window-level.

| Keys | Action |
| --- | --- |
| `Ctrl+P` | Quick open (requests, hosts, databases) |
| `Ctrl+Shift+P` | Command palette |
| `Ctrl+E` | Switch environment |
| `Ctrl+B` | Show / hide sidebar |
| `Ctrl+Shift+F` | Search the sidebar |
| `Ctrl+Alt+Down` | Sidebar: next collection |
| `Ctrl+Alt+Up` | Sidebar: previous collection |

## Workspace

Window-level.

| Keys | Action |
| --- | --- |
| `Ctrl+Shift+S` | Sync workspace |
| `F1`, `Ctrl+/` | Keyboard shortcuts |
| `Ctrl+,` | Preferences |
| `Ctrl+Alt+B` | Switch branch |
| `Ctrl+Shift+B` | New branch |
| `Ctrl+Shift+R` | Pull requests |
| `Alt+Home` | Workspace home (collections) |
| `Ctrl+Alt+G` | Source control |

## View

Window-level.

| Keys | Action |
| --- | --- |
| `Ctrl+=` | Zoom in |
| `Ctrl+-` | Zoom out |
| `Ctrl+0` | Reset zoom |

## Sidebar

With focus in the sidebar tree or the environment list.

| Keys | Action |
| --- | --- |
| `Ctrl+Shift+F` | Search the sidebar (the same action as in Navigation; rebinding one rebinds both) |
| `Enter` | Open |
| `Ctrl+Enter` | Open and send |
| `F2` | Rename |
| `Del` | Delete |
| `Ctrl+D` | Duplicate |
| `Ctrl+C` | Copy request or folder |
| `Ctrl+V` | Paste into the selected folder |
| `Alt+Up` / `Alt+Down` | Move up / down, fixed |
| `Right` / `Left` | Expand / collapse (or go to child / parent), fixed |
| `*` | Expand everything under the item, fixed |
| `A-Z` | Jump to the next item starting with the typed text, fixed |
| `Esc` | Clear the search, fixed |

## Request

With focus in a request tab (HTTP, GraphQL, WebSocket, gRPC, SSE, Socket.IO, MQTT).

| Keys | Action |
| --- | --- |
| `Ctrl+Enter` | Send request (WebSocket: connect / send message; gRPC: invoke / send; SSE: connect; Socket.IO: connect / emit; MQTT: connect / publish) |
| `Esc` | Cancel the running request (SSE, Socket.IO, MQTT: the connect) |
| `Ctrl+S` | Save request |
| `Ctrl+L` | Focus the URL |
| `Ctrl+Alt+1…7` | Params, Headers, Body, Auth, Scripts, Settings, Examples, fixed |
| `Ctrl+Alt+F` | Beautify JSON body |
| `Ctrl+Alt+C` | Show / hide the code snippet panel |
| `Ctrl+Shift+C` | Copy request as cURL |
| `Ctrl+Alt+L` | Response below / beside the request |
| `Ctrl+F` / `Ctrl+H` | Find / replace in an editor, fixed |
| `Ctrl+Space` | Suggestions: header names and values; in scripts pf.*, names the script declares, variables and response fields, fixed |
| `Alt+Up` / `Alt+Down` | Move the selected script step up / down, fixed |
| `Insert` | Add a script step after the selected one |
| `Del` | Delete the selected script step |
| `F2` | Rename the selected script step |
| `Space` | Enable / disable the selected script step |
| `Space` | Enable / disable a params, headers, form or variables row (on its check box; Shift+Tab from the key), fixed |

## gRPC

With focus in a gRPC request tab.

| Keys | Action |
| --- | --- |
| `Ctrl+Enter` | Invoke the method; on an open client / bidi stream, send the composer's message |
| `Ctrl+Shift+Enter` | End the request stream |
| `Esc` | Cancel the call |
| `Ctrl+Space` | Message fields and enum values at the caret, fixed |
| `Ctrl+Shift+G` | Copy the call as grpcurl |

## Response

With focus inside the response pane.

| Keys | Action |
| --- | --- |
| `Ctrl+F` | Find in the response body |
| `Ctrl+Shift+F` | JSONPath filter |
| `Ctrl+Alt+1` | Body: Pretty |
| `Ctrl+Alt+2` | Body: Raw |
| `Ctrl+Alt+3` | Body: Tree |
| `Ctrl+Alt+4` | Body: Preview |
| `Ctrl+Alt+5` | Body: Visualize |
| `Ctrl+Shift+H` | Response history |
| `Ctrl+Shift+Y` | Copy response body |
| `Ctrl+=` | Preview: zoom in (while an HTML preview has focus) |
| `Ctrl+-` | Preview: zoom out (while an HTML preview has focus) |
| `Ctrl+0` | Preview: actual size (while an HTML preview has focus) |

## Drafts

Window-level.

| Keys | Action |
| --- | --- |
| `Ctrl+Alt+S` | Save all unsaved tabs |
| `Ctrl+Alt+U` | Show unsaved changes |

## Diff

In any diff view (changes browser, history, compare, merge). Click the diff first to give it focus.

| Keys | Action |
| --- | --- |
| `F7` | Next change |
| `Shift+F7` | Previous change |
| `Ctrl+Enter` | Commit (Uncommitted changes window, also from the message box) |

## SQL

In a SQL query tab and the results grid ([Databases](databases.md)).

| Keys | Action |
| --- | --- |
| `Ctrl+Alt+D` | Databases explorer (window level) |
| `Ctrl+Alt+Q` | New SQL query (window level) |
| `Ctrl+Enter` | Run the selection, or the statement at the caret |
| `Ctrl+Shift+Enter` | Run every statement |
| `Esc` | Cancel the running query |
| `Ctrl+Shift+E` | Explain the statement at the caret |
| `Ctrl+Alt+E` | Explain analyze (runs it; rolled back on PostgreSQL) |
| `Shift+Alt+F` | Format SQL |
| `Ctrl+Shift+/` | Comment or uncomment the selected lines |
| `Ctrl+Space` | Tables, columns, functions and keywords at the caret, fixed |
| `Ctrl+C` | Results grid: copy the selected cells (tab-separated); `Ctrl+Shift+C` with headers, fixed |
| `Enter`, `F2` | Results grid: open the value viewer (data editor: edit the cell), fixed |
| `Delete` | Data editor: mark the selected rows deleted (again: keep them), fixed |
| `Ctrl+Shift+U` | Data editor: set a new UUID in the selected cells of a UUID column, fixed |
| `Ctrl+Arrow keys` | Results grid: jump to the first or last row or column (Shift extends the selection), fixed |
| `Shift+F10` | Results grid: the cell's menu (copy, view value, load full value), fixed |

## Diagram

On the canvas of a [database diagram](erd.md).

| Keys | Action |
| --- | --- |
| `Ctrl+Z` | Undo the last diagram edit |
| `Ctrl+Y` | Redo (also Ctrl+Shift+Z) |
| `Delete` | Delete the selected tables, notes and areas, or the selected relationship |
| `Ctrl+A` | Select every table, note and area |
| `Ctrl+C` | Copy the CREATE statements of the selected tables |
| `Shift+1` | Fit the whole diagram in view |
| `Insert` | New table in the middle of the view |
| Arrow keys | Move the selection one grid step (Shift: ten), fixed |
| `+` / `-` | Zoom in / out (Ctrl+wheel: at the pointer), fixed |
| `Space`+drag | Pan (also the middle button or the wheel), fixed |
| `Esc` | Clear the selection, fixed |

## Message brokers

In the Message brokers pane and broker tabs ([Message brokers](message-brokers.md)). The lists are results grids: the grid keys above apply.

| Keys | Action |
| --- | --- |
| `Ctrl+Alt+M` | Message brokers (window level) |
| `Enter` | Broker lists: open the selected queue, exchange, connection, channel or node, fixed |
| `F5` | Broker tab: refresh now, fixed |

## Proxmox VE

In the Proxmox VE pane and its details tabs ([Proxmox VE](proxmox.md)).

| Keys | Action |
| --- | --- |
| `Ctrl+Alt+P` | Proxmox VE (window level) |
| `Enter` | Proxmox: a running guest's console (graphical for a VM), else its details; open or close a connection, node or group, fixed |
| `Ctrl+Enter` | Proxmox: the selected guest's or node's details, fixed |
| `F2` | Proxmox: edit the selected connection, rename the selected group, fixed |
| `Delete` | Proxmox: delete the selected connection or group from the workspace (asks first), fixed |
| `F5` | Proxmox: connect the selected connection now; in a details tab, refresh, fixed |

## Scripts

In the Scripts pane ([Script library](script-library.md)).

| Keys | Action |
| --- | --- |
| `Ctrl+Alt+J` | Script library (window level) |
| `Enter` | Scripts pane: open the selected script, or open or close a folder, fixed |
| `F2` | Scripts pane: rename, fixed |
| `Delete` | Scripts pane: delete, fixed |

## Remote hosts

In the Remote hosts pane ([Remote hosts](remote-hosts.md)).

| Keys | Action |
| --- | --- |
| `Ctrl+Alt+H` | Remote hosts (window level) |
| `Enter` | Hosts: open the selected host (its first action, else the editor) or folder, fixed |
| `F2` | Hosts: rename the selected host or folder, fixed |
| `Delete` | Hosts: delete the selected hosts and folders (asks first), fixed |
| `Ctrl+D` | Hosts: duplicate the selected host, fixed |

In the SFTP file explorer and the run-on-hosts tab ([SSH terminal, files and commands](ssh-sessions.md)).

| Keys | Action |
| --- | --- |
| `Enter` | Files: open the selected folder, or edit the selected file, fixed |
| `Backspace` | Files: up a folder, fixed |
| `Ctrl+L` | Files: type a path to go to, fixed |
| `F5` | Files: refresh the folder (and forget the cached listings), fixed |
| `F2` | Files: rename the selected file or folder, fixed |
| `Delete` | Files: delete the selection (asks first), fixed |
| `Ctrl+Enter` | Run on hosts: run the command on every host, fixed |

## Terminal

In terminal tabs ([Terminal](terminal.md)). Other Ctrl+letter keys go to the shell; on macOS the terminal's keys use Cmd.

| Keys | Action |
| --- | --- |
| `` Ctrl+Shift+` `` | New terminal (window level) |
| `Ctrl+Shift+C`, `Ctrl+Insert` | Copy the selection (`Ctrl+C` too, while text is selected), fixed |
| `Ctrl+Shift+V`, `Shift+Insert` | Paste (`Ctrl+V` too on Windows), fixed |
| `Ctrl+Shift+F` | Find in the output and history, fixed |
| `Ctrl+Shift+A` | Select all, fixed |
| `Shift+PageUp`, `Shift+PageDown` | Scroll the history a page, fixed |
| `Ctrl+=`, `Ctrl+-`, `Ctrl+0` | Text size (also `Ctrl`+wheel), fixed |
| `Ctrl`+click | Open the link under the pointer, fixed |

## Remote desktop

[Remote desktop](remote-desktop.md). Inside a session the keys go to the remote computer, except the Remote Desktop client's own keys.

| Keys | Action |
| --- | --- |
| `Ctrl+Alt+R` | Remote desktop: quick connect (window level) |
| `Ctrl+Alt+End` | In a session: Ctrl+Alt+Del on the remote computer, fixed |
| `Ctrl+Alt+Break` | In a session: full screen on / off, fixed |
| `Ctrl+Alt+Minus` | In a session: copy the active remote window (Alt+Print Screen there), fixed |

## VNC console

[VNC viewer](vnc-viewer.md). While the screen has the keyboard every key goes to the remote machine, except `Ctrl+Tab` and `Alt+F4`.

| Keys | Action |
| --- | --- |
| `Ctrl+Alt+V` | VNC viewer: quick connect (window level) |
| `Ctrl+Alt+End` | In a console: Ctrl+Alt+Del on the remote machine, fixed |

## Ansible

In the Ansible pane and its editors ([Ansible](ansible.md)).

| Keys | Action |
| --- | --- |
| `Ctrl+Alt+A` | Ansible (window level) |
| `Ctrl+Shift+F5` | Run the playbook (from a playbook or run tab) |
| `Enter` | Ansible pane: open the selected playbook, inventory or role, fixed |
| `F2` | Ansible pane: rename, fixed |
| `Delete` | Ansible pane: delete; task list: delete the selected task, fixed |
| `Insert` | Task list: add a task (the module picker), fixed |
| `Alt+Up` / `Alt+Down` | Task list: move the selected task up or down, fixed |
| `Ctrl+D` | Task list: duplicate the selected task, fixed |

## Server management

In server tabs and log views ([Server management and logs](server-management.md)).

| Keys | Action |
| --- | --- |
| `F5` | Server tab: read the host and the section on screen again, fixed |
| `Ctrl+F` | Log view: search the lines, fixed |
| `End` | Log view: follow new lines again (in the list), fixed |
| `Enter` | Log view: jump to the time typed in **Jump to**, fixed |

## Plugins

A [plugin](plugins.md) can give its commands default shortcuts. PostFree ships no plugin shortcuts of its own. They appear in the cheat sheet and in Preferences > Keyboard under the plugin's name, and you can rebind them like any other. A built-in shortcut always wins: a plugin's shortcut that clashes with one, or with an earlier plugin's, isn't bound, and the Extensions window says so on that plugin. The [sample plugin](../developer/writing-plugins.md) uses `Ctrl+Alt+Shift+H` for its **Say hello** command.

## Other keys

These are not in the registry and can't be rebound:

| Where | Keys | Action |
| --- | --- | --- |
| Command palette and quick open | `Up` / `Down`, `Page Up` / `Page Down` | Move the selection |
| Command palette and quick open | `Enter`, `Ctrl+Enter` | Run or open; open and send a request |
| Command palette and quick open | `Esc` | Close |
| Diff view | `Up`, `Down`, `Home`, `End`, `Page Up`, `Page Down`, `Enter` | Move the current row; expand a folded run |
| Branch picker | `Up` / `Down`, `Enter` | Move; switch to the branch (or start a new branch when nothing matches) |

See [Command palette](command-palette.md) and [Git](git.md#diff-view).

## Same keys in different areas

Some default keys appear in several areas on purpose (for example `Ctrl+S`, `Ctrl+Shift+F`, `Ctrl+Alt+1…4`, `Ctrl+Enter`). The binding of the area that has focus takes the key: with focus in a request, `Ctrl+S` saves that request rather than running the window's Save. Preferences > Keyboard only warns about clashes that involve a shortcut you changed.
