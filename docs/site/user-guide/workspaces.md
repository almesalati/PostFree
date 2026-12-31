# Workspaces

A workspace is a folder that holds your collections, environments and monitors as JSON files. PostFree makes it a git repository when it opens it, and commits your changes automatically. The file layout is described in [Workspace format](../workspace-format/index.md).

## First run

With no workspace open, PostFree shows the **workspaces home**: **Create workspace**, **Open folder**, **Import** and **Sign in**, and a card for every workspace you have opened. On later starts PostFree reopens the most recent workspace that still exists, unless you turn that off in Preferences > General.

## Creating a workspace

Use **Create workspace** on the welcome view, **File > New workspace…**, or the toolbar's workspace switcher. Pick a new or empty folder. PostFree creates:

- `workspace.json` with the workspace's name (the folder's name),
- `collections/` and `environments/` folders,
- a `.gitignore` that excludes `.postfree/`, the folder for local-only state.

It then opens the workspace and initialises a git repository in it.

**Import** on the welcome view creates a workspace first and then imports Postman, Insomnia, OpenAPI or cURL files into it. See [Import and export](import-export.md).

## Sample requests

**Help > Add sample requests** (also in the command palette, and a button on the home page of a workspace with no collections) adds a **Sample requests** collection: ready-to-send examples against public echo services (httpbin.org, jsonplaceholder.typicode.com, a public GraphQL API). It covers methods and body types, auth, HTML/XML/image responses, chained requests through variables, request and response transforms, the visualizer and `pf.sendRequest`. It's an ordinary collection: edit or delete it like any other.

## Opening a workspace

- **Open folder** (welcome view) or **File > Open workspace folder…**: pick a folder that contains a `workspace.json`. Any other folder is refused with a hint to use **New workspace** instead.
- **File > Open recent** or the toolbar's workspace switcher: the last ten workspaces you opened.
- The **workspaces home** (below): every workspace you opened.
- Pass a workspace folder on the command line: `PostFree <folder>`. See [Install](install.md#command-line-options).

A workspace is opened by one window at a time. Opening a workspace that another PostFree window has open shows "is open in another window". Files are read in the background behind an "Opening…" overlay.

A workspace that opens with no tabs to restore shows its **Home** page: every collection with its description and request and folder counts, the one the sidebar shows marked **In sidebar**, and **New collection**. The button next to **New collection** switches between a list and boxes. Click a collection to show it in the sidebar (the page stays open); double-click it, or press Enter, to also open its settings. Arrow keys move through the list and Space shows the highlighted one in the sidebar. Right-click a collection (or press the context-menu key or Shift+F10) to show it in the sidebar and open its menu, the same as the sidebar's: open settings, new requests and folders, run, monitor, mock server, export, copy, **Rename** (in the sidebar's collection picker), **Duplicate**, **Delete**, history and blame. Open the page any time with **Workspace > Home**, Alt+Home, the command palette, or the home button next to the collection picker; there is one per workspace.

![A workspace's Home page: its collections with their descriptions and counts, one marked In sidebar](../images/user-guide/workspace-home.png)

Switching to another workspace closes the current one. Its unsaved tabs are kept as drafts and come back when you reopen it (see [Drafts and unsaved changes](#drafts-and-unsaved-changes)), and its pending changes are committed.

## The workspaces home

**Workspace > All workspaces** (also in the toolbar's workspace menu, the command palette, and **All workspaces** at the top of a workspace's Home page) shows every workspace you have opened, up to 100, as cards. Each card shows:

- the workspace's name and folder;
- its collection, request and environment counts, and when it last changed;
- **Open** for the open workspace and **Shared** for one synced with a server.

![The workspaces home: the start cards above a card for each opened workspace, with its folder and counts](../images/user-guide/workspaces-all.png)

A folder that no longer exists is dimmed. Type in the search box to filter by name or folder.

Click a card to open that workspace on its **Home** page, the list of its collections, or to return to the open one. Right-click a card to **Show folder** or **Remove from list** (the folder is not touched). **Back to…** or Esc returns to the open workspace.

## Cloning a workspace from a server

Shared workspaces come from a PostFree server. Open **File > Server workspaces…** (or **Sign in** on the welcome view), sign in, select a workspace and choose **Open** to clone it into a folder named after it under `PostFree` in your home folder, or **Open in…** to pick the parent folder. A workspace you cloned before is opened from its existing folder. See [Collaboration server](collaboration.md).

## The sidebar

The sidebar (the **Collections** tool window, Ctrl+B) has, from the top:

1. The **collection picker**: the active collection's name and request count. Click the name to open the collection's settings; right-click it for the collection's menu. The arrow next to it opens a list of collections with a **Find a collection** box, **All collections** (show every collection in one tree, for example to drag items between them), **New collection…** and **Follow the active tab** (switching tabs selects the tab's request or folder in the list and, for a tab from another collection, switches the sidebar to that collection; folders you collapsed stay collapsed). Ctrl+Alt+Down and Ctrl+Alt+Up go to the next and previous collection.
2. The **filter box** and a **New…** button (HTTP, GraphQL, WebSocket or gRPC request, folder, collection, environment, Import…).
3. The **COLLECTIONS** section: the active collection's folders and requests.
4. The **ENVIRONMENTS**, **HISTORY** and **MONITORS** sections.

Each section header collapses or expands its section, and the lower sections can be resized by dragging their top edge. Section state is remembered for the app, not per workspace.

### Collections, folders and requests

A **collection** is a top-level folder. Folders nest to any depth. Each request row shows a badge: the HTTP method (`DEL` for DELETE), `GQL`, `WS` or `gRPC`. Folders show how many requests they contain, and an empty folder shows "No requests yet. Ctrl+N". A dot marks an item whose open tab has unsaved changes, and teammates working on an item show as avatars (see [Collaboration server](collaboration.md)).

Click a request to open it, and a folder to expand or collapse it.

### Creating items

New items go into the selected sidebar row's folder, else the active collection, else the folder of the active tab:

| Item | How |
|---|---|
| Request | Ctrl+N (HTTP), the toolbar's **New** and its arrow, the sidebar's **New…** button, **File > New**, or **New** in a collection or folder's context menu. |
| Folder | **New > Folder** in a context menu, the sidebar's **New…** button, or **File > New > Folder**. |
| Collection | Ctrl+Shift+N, **New collection** when right-clicking empty space in the list, **Create a collection** in an empty workspace, or **New collection…** in the collection picker. |

A new item appears in rename mode: type a name and press Enter (Esc cancels). New requests also open in a tab.

### Context menus

Right-click a row for its menu.

| Menu entry | Collection | Folder | Request |
|---|---|---|---|
| **Open settings** / **Open** (Enter) | ✓ | ✓ | ✓ |
| **Open in new tab** | | | ✓ |
| **Send** (Ctrl+Enter): open and send | | | ✓ |
| **New** > request kinds, **Folder** | ✓ | ✓ | |
| **Run collection…** / **Run folder…** | ✓ | ✓ | |
| **Monitor…** | ✓ | | |
| **Mock server…** | ✓ | ✓ | |
| **Export > Postman v2.1…** | ✓ | ✓ | |
| **Copy** > **Name**, **Id** | ✓ | ✓ | |
| **Copy** > **URL**, **As cURL** | | | ✓ |
| **Move to**, **Move to collection…** | | ✓ | ✓ |
| **Rename** (F2) | ✓ | ✓ | ✓ |
| **Duplicate** (Ctrl+D) | ✓ | ✓ | ✓ |
| **Delete** (Del) | ✓ | ✓ | ✓ |
| **History…** (the item's git history) | ✓ | ✓ | ✓ |
| **Response history…** | | | ✓ |

Right-clicking empty space in the list offers **New collection**, **Import…**, **Expand all**, **Collapse all** and **Workspace history…**.

- **Rename** edits the name in place. Renaming a request or folder renames its file or directory on disk.
- **Duplicate** creates a copy named "<name> Copy" next to the original, with everything under it for a folder or collection.
- **Delete** asks first ("This cannot be undone"); deleting a folder or collection deletes everything in it.
- **Copy > As cURL** copies the saved request as a curl command with variables resolved.

### Moving and reordering

- **Drag and drop**: drop an item on a folder to move it into that folder; drop it on a request, or on the top edge of a folder, to place it just before that item. Collections only reorder among themselves. A folder can't be moved into itself.
- **Move to** lists every folder the item can move to as "Collection / Folder"; **Move to collection…** moves it to the top level of another collection.
- **Alt+Up / Alt+Down** moves the selected item among its siblings of the same kind.
- **Ctrl+C / Ctrl+V** copies an item and pastes a copy into the selected folder, in any collection. Pasting into the item's own parent (or a folder into itself) makes a "Copy" like Duplicate.

Moves and reorders are saved to disk at once (the order is kept in each item's file).

### Filtering and sorting

Type in the filter box (Ctrl+Shift+F) to filter requests and folders by name. Matching is a case-insensitive substring match; a matching folder shows its whole contents, and folders that contain matches expand. Down moves from the box into the list; Esc clears the filter.

The **Filter** button in the COLLECTIONS header narrows the list further:

| Filter | Shows |
|---|---|
| **Method** | Requests with the checked methods (GET, POST, PUT, PATCH, DELETE, HEAD, OPTIONS). |
| **Kind** | HTTP, GraphQL, WebSocket or gRPC requests. |
| **Has unsaved changes** | Requests whose tab has unsaved changes. |
| **Search all collections** | Apply the filter box and filters to every collection, not just the active one. |
| **Clear filters** | Turn the filters off. |

When nothing matches, the list says "Nothing matches the filter." with a **Clear filter** button.

The **Sort** button orders the list by **Manual order** (the saved order), **Name** or **Method**. Folders always come first. Sorting only changes the display, never the files.

The other COLLECTIONS header buttons are **Reveal the active tab**, **Expand all** and **Collapse all**. In a narrow sidebar they move into a **More** menu.

### Sidebar keyboard

| Keys | Action |
|---|---|
| Enter | Open |
| Ctrl+Enter | Open and send |
| F2 | Rename |
| Del | Delete |
| Ctrl+D | Duplicate |
| Ctrl+C / Ctrl+V | Copy an item / paste a copy into the selected folder |
| Alt+Up / Alt+Down | Move up / down |
| Right / Left | Expand / collapse, or go to the child / parent |
| `*` | Expand everything under the item |
| Typing | Jump to the next item starting with the typed text |
| Esc | Clear the search |

### Environments, History and Monitors sections

- **ENVIRONMENTS** lists the environments of the selected collection and the shared ones; a button shows those of all collections. The circle before a name makes it active; clicking the check mark of the active one deactivates it. Click a name to edit it. Its context menu has **Set active**, **Edit**, **Duplicate**, **Rename** and **Delete**. The **+** button creates an environment and the gear opens the Variables tab. See [Variables and environments](variables.md).
- **HISTORY** lists requests sent from this window, newest first, with their status and time (up to 50; Preferences > General > Sidebar history entries changes it). On opening a workspace it is seeded from the saved response history. Entries follow a request's name and method, and go when it is deleted. Click an entry to open the request; the delete button clears the list (not the saved history). See [History and compare](response-history.md).
- **MONITORS** lists monitors with a passed / failed / off dot. Click one, or the open button, to open the monitors window. See [Monitors](monitors.md).

## Collection and folder settings

Open a collection or folder (Enter, **Open settings**, or the collection picker's name) to edit its settings in a tab:

| Tab | Contents |
|---|---|
| **Overview** | A description in Markdown (headings, emphasis, lists, links, code, tables, task lists), shown rendered; **Edit** shows its source, press it again to read it. Raw HTML shows as text. |
| **Auth** | Auth used by every request below that is set to Inherit. See [Authentication](authentication.md). |
| **Scripts** | Pre-request and post-response scripts that run for every request below. See [Scripts](scripts.md). |
| **Variables** | Collection variables (collections only). See [Variables and environments](variables.md). |

Save with Ctrl+S or the save button next to the name.

## Tabs

Each request, collection or folder opens in at most one tab; opening it again selects the existing tab. There are no preview tabs. The environments editor is a tab too.

| Action | How |
|---|---|
| Next / previous tab in most-recently-used order | Ctrl+Tab / Ctrl+Shift+Tab (hold Ctrl to keep stepping) |
| Next / previous tab in tab order | Ctrl+PageDown / Ctrl+PageUp |
| Go to tab 1 to 8, or the last tab | Ctrl+1 … Ctrl+8, Ctrl+9 |
| Close | Ctrl+W, the tab's close button, or middle-click |
| Reopen closed tab | Ctrl+Shift+T (the last 20 closed tabs) |
| Close all tabs | **File > Close all tabs** |
| Pin / unpin | **Request > Pin tab**, or the tab's context menu |
| Duplicate the item behind the tab | **Request > Duplicate**, or the tab's context menu |
| Reveal in sidebar | **Request > Reveal in sidebar**, the tab's context menu, or a breadcrumb segment in a request tab |

Pinned tabs stay at the left of their pane and are skipped by **Close others**, **Close to the right**, **Close all** and **Close saved**. Pinning is not kept between sessions.

Closing a tab with unsaved changes asks whether to save first (**Save**, **Don't save**, or cancel).

Tabs can be split (**Split right**, **Split down**) or floated in their own window from the tab's context menu. See [the main window](index.md#tabs-and-the-dock-layout).

## Drafts and unsaved changes

Edits to a request or folder stay in its tab until you save; the tab shows a dot and the sidebar row a dot. Save with Ctrl+S, **File > Save**, or the tab's **Save** button. **File > Save all** (Ctrl+Alt+S) saves every unsaved tab in one go.

### Session

PostFree keeps your session in the workspace's `.postfree/session.json`, written about two seconds after a change and when the workspace closes. It restores:

- the open tabs, their selected sub-tab and the active tab,
- unsaved edits of request and folder tabs (drafts),
- each request tab's last response (bodies up to 256 KB),
- the sidebar's expanded folders, selection, filter text and active collection.

So unsaved edits survive closing the app or switching workspaces. Edits in the Variables tab are not kept, because they can hold secret values.

If the saved item changed on disk while you were away (a sync or a teammate's change), the restored tab shows the remote-change bar described below. If the item was deleted, the draft comes back as an item you can save as new.

### The Unsaved changes window

**File > Unsaved changes…** (Ctrl+Alt+U), or the "N unsaved" item in the status bar, opens a window that lists every tab with unsaved changes, grouped by collection, with where it lives and how long ago it was edited ("restored draft" for drafts from an earlier session). Rows also flag **Changed remotely** and **Deleted remotely**.

| Control | Action |
|---|---|
| **Save all** | Save every unsaved tab. |
| **Discard all** | Revert every unsaved tab to its saved version, after a confirmation. |
| Row **Save** | Save that tab. |
| Row **Show diff** | Compare the unsaved edits with the saved version side by side. |
| Row **Discard** | Revert that tab. |
| Double-click a row | Bring its tab to the front. |

When everything is saved, the window shows "All changes saved".

### Closing the window with unsaved changes

Closing the main window with unsaved tabs opens a prompt listing them with checkboxes:

- **Save selected and close** saves the checked items, then closes.
- **Don't save** closes without saving. Request and folder edits stay as local drafts and come back when you reopen the workspace.
- **Cancel** keeps the window open.

### Remote changes to an open tab

When a sync or a teammate changes an item whose tab is clean, the tab reloads silently. When the tab has unsaved changes, a bar appears instead:

| Situation | Buttons |
|---|---|
| "Changed by sync/teammate while you were editing." | **Reload (discard mine)**, **Keep mine (overwrite on save)**, **Compare** |
| "Deleted remotely. Your edits are still here." | **Save as new**, **Close** |

## Automatic commits

Every change that reaches disk (saving, creating, renaming, moving, deleting, importing, environment edits) is recorded for a git commit. Changes made within about two seconds of each other become one commit, with a message such as "Rename Users" or "Save 3 items"; a burst of several changes gets a summary line and a list. Pending changes are committed when the workspace closes. You never need to commit by hand.

If git is unavailable, or a commit fails, the reason shows in the sync status. Syncing with a server, history, branches and conflicts are covered in [Git](git.md).
