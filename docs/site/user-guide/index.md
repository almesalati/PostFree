# User guide

PostFree is an offline-first API client. Everything you build lives in a **workspace**: a folder that is also a git repository, holding collections, folders, requests, environments and monitors as JSON files. The desktop app runs on Windows, macOS and Linux. A collaboration server is optional; without one, PostFree works entirely on your machine.

New here? [Getting started](getting-started.md) goes from the first launch to a tested collection.

This page is a tour of the main window. The other pages in this guide cover each feature in detail.

## The main window

![The PostFree main window: toolbar, collections sidebar, a request tab with its response, and the status bar](../images/user-guide/http-request-params.png)

From top to bottom the window has a title bar with the menu, the toolbar, the docking area (sidebar, tabs and console) and the status bar.

### Menu bar

The menu bar sits in the title bar on Windows and Linux. On macOS the same commands are in the system menu bar, and **Preferences…** is in the application menu (Cmd+,) instead of the File menu.

| Menu | What it holds |
|---|---|
| File | New request / collection / folder / environment, **New workspace…**, **Open workspace folder…**, **Open recent**, **Server workspaces…**, **Import… (Postman, Insomnia, OpenAPI, cURL)**, **Save**, **Save all**, **Unsaved changes…**, tab commands, **Preferences…**, **Exit** |
| Edit | Undo, redo, clipboard commands for the focused editor, **Find in sidebar** |
| View | **Command palette…**, **Quick open…**, panels, theme, density, **Request beside response**, zoom, **Reset layout** |
| Request | **Send**, **Duplicate**, **Copy URL**, **Reveal in sidebar**, **Pin tab**, **Run collection…**, **Request history…**, **Compare with…**, **Blame** |
| Workspace | Environment and collection switching, **Environments**, **Cookies…**, **Mocks…**, **Monitors…**, **Sync**, **History…**, branches, pull requests, server workspaces, sign in and out |
| Tools | **Developer tools**, **Assistant**, **Network**, **New terminal**, **Remote desktop…**, **VNC viewer…**, **Extensions…** ([plugins](plugins.md)), and the commands plugins add |
| Help | **Keyboard shortcuts**, **About PostFree** |

Every menu command is also in the command palette (Ctrl+Shift+P). See [Command palette and quick open](command-palette.md).

On macOS, shortcuts written with Ctrl in this guide use Cmd, except where a page says otherwise.

### Toolbar

Left to right:

- **Workspace switcher**: the open workspace's name. Click it for the recent workspaces and **New workspace…**, **Open workspace folder…** and **Server workspaces…**.
- **New**: a new HTTP request (Ctrl+N). The arrow next to it lists every kind of new item (GraphQL request, WebSocket, gRPC request, collection, folder, environment) and Import.
- **Go to…**: opens quick open (Ctrl+P) on requests, hosts and database connections.
- **Run**, **Monitors**, **Mocks**, **Pull requests**: the collection runner, monitors (with a badge counting failing monitors), the local mock server (with a dot and the port while it runs) and pull requests.
- **Tools**: developer tools, network tools and the assistant.
- **Sync** and **History**: sync with the workspace's remote, and the workspace's git history. The Sync icon shows the sync state (idle, syncing, local only, synced, error, conflict).
- On the right: the **active environment** picker, a **peek** button that lists the active environment's variables (secrets masked) with an **Edit** link, **Cookies**, the account button and **Settings** (Preferences, theme, density, panels, keyboard shortcuts, reset layout).

The toolbar adapts to the window width: it first shortens boxes, then hides labels, then moves Run, Monitors, Mocks, Pull requests and Cookies into a **More** (…) menu.

### Sidebar

The **Collections** tool window on the left has a collection picker, a filter box and four sections: **COLLECTIONS**, **ENVIRONMENTS**, **HISTORY** (requests sent recently) and **MONITORS**. Show or hide it with Ctrl+B. See [Workspaces](workspaces.md#the-sidebar).

### Tabs and the dock layout

Requests, collection and folder settings, and the environments editor open as tabs in the centre. Each request has at most one tab. Tab headers show the request's method badge, a dot when the tab has unsaved changes and a pin when pinned. Right-click a tab for **Close**, **Close others**, **Close to the right**, **Close all**, **Close saved**, **Pin tab**, **Duplicate**, **Reveal in sidebar**, **Copy URL**, git history commands, and the layout commands **Split right**, **Split down** and **Float**. Middle-click closes a tab.

Two open tabs of the same name show the folder that tells them apart. When the tabs don't fit, the strip scrolls (mouse wheel or the arrows) and slides to the tab you select. At its right end, **+** creates a request and the arrow lists every open tab.

The sidebar and console are dockable tool windows: drag them to another edge, auto-hide them or float them. The layout is saved when the app closes and restored on the next start; **View > Reset layout** goes back to the built-in one (sidebar on the left, tabs in the middle, console auto-hidden at the bottom).

With no tab open, the tab area lists a few starter shortcuts.

### Console

The **Console** tool window shows the script console output of the active request after a send (`console.log` lines from pre-request and post-response scripts). It starts auto-hidden at the bottom edge; toggle it from **View > Panels > Console**. See [Scripts](scripts.md).

### Status bar

Left: the sync state (click to sync, or, for a local-only workspace, to open Server workspaces), the current git **branch** (click for the branch picker), **Uncommitted changes**, your account and server, the realtime connection state and any server problem.

Right: the number of **unsaved** tabs (click for the unsaved changes window), the zoom level when it isn't 100% (click to reset) and the active environment (click to switch).

### Welcome view

With no workspace open, the window shows the welcome view:

| Card | Action |
|---|---|
| **Create workspace** | Pick a new or empty folder and create a workspace there. |
| **Open folder** | Open an existing workspace folder. |
| **Import** | Create a workspace, then import Postman, Insomnia, OpenAPI or cURL files into it. |
| **Sign in** | Open **Server workspaces** to sign in to a PostFree server and open a shared workspace. |

Below the cards, **Workspaces** shows a card for each workspace you opened before, with a search box. See [the workspaces home](workspaces.md#the-workspaces-home).

### Other windows

Several features open in their own windows: Preferences, Cookies, the collection runner, mock servers, monitors, pull requests, unsaved changes, server workspaces and git views (history, changes, blame, merge). Each has its own page in this guide.

### Workspace notices

When something non-fatal goes wrong, such as an unreadable local file being set aside, a **Workspace** warning bar appears above the tabs. Close it once read.

## Where to go next

- [Getting started](getting-started.md): your first request, variable, test and run.
- [Install](install.md): installers, app data, command-line options.
- [Workspaces](workspaces.md): creating and opening workspaces, the sidebar, tabs and drafts.
- [HTTP requests](http-requests.md), [GraphQL](graphql.md), [WebSocket](websocket.md), [gRPC](grpc.md): the request editors.
- [Authentication](authentication.md) and [Code snippets](code-snippets.md).
- [Variables and environments](variables.md), [Dynamic variables](dynamic-variables.md), [Cookies](cookies.md).
- [Response viewer](responses.md) and [History and compare](response-history.md).
- [Scripts](scripts.md), [pf API reference](pf-api.md), [Collection runner](collection-runner.md), [Mock servers](mocks.md), [Monitors](monitors.md), [Import and export](import-export.md).
- [Git](git.md), [Pull requests](pull-requests.md), [Collaboration server](collaboration.md).
- [Command palette and quick open](command-palette.md), [Preferences](preferences.md), [Keyboard shortcuts](keyboard-shortcuts.md), [Themes and density](themes.md).
- [Workspace format](../workspace-format/index.md): what the files on disk look like.
