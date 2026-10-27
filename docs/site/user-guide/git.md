# Git

Every PostFree workspace is a git repository. The app commits your edits for you (or lets you commit them yourself), syncs with the collaboration server when the workspace is linked to one, and gives you history, diffs, blame, branches and merges without leaving the app. You never need a git client, but the folder is an ordinary repository and any git tool can read it.

## The workspace repository

When a workspace opens, PostFree makes sure its folder is a git repository:

- A folder that is not a repository yet is initialized on branch `main`, and everything in it becomes the `Initial commit`.
- `core.autocrlf` is turned off for the repository, so the bytes on disk are the committed bytes (workspace files are written with LF line endings on every OS).
- The local state folder `.postfree/` (secrets, drafts, cookies, response history, local pull requests) is added to the repository's `.git/info/exclude`, so it is never staged, whatever the committed `.gitignore` says. See [Local state](../workspace-format/local-state.md).

If git can't be used (for example the folder is not writable), the status shows `Git unavailable: …` and the git features stay off for that workspace.

## Auto-commit

By default you never commit by hand. Every change PostFree writes to the workspace (saving a request, renaming, moving, deleting, editing environments or monitors, importing, restoring an old version, a change applied from a teammate) is recorded, and about 2 seconds after the last change in a burst everything is committed as one commit:

- One change: the commit message is that change, for example `Save 1 item` or `Delete environment Staging`.
- Several changes: the message is `<first change> and N more`, followed by a bulleted list of every change.

The commit stages everything in the working tree (except `.postfree/`). Auto-commit is skipped while a merge is in progress, so conflict markers are never committed.

When you close the window or switch workspaces, pending changes are committed right away so nothing in the 2-second window is lost.

### Committing yourself

Turn off Preferences > General > Git > **Commit changes automatically** to choose when to commit and what the message says. The setting applies to the open workspace at once.

- Edits are still written to the workspace folder straight away; they just stay uncommitted. The status bar's Uncommitted changes item shows how many files changed (`3 uncommitted`), updated shortly after each change.
- **Workspace > Commit…** (or the status bar item, or Workspace > Uncommitted changes…) opens the [changes browser](#changes-browser) with a commit area. The message is prefilled with what auto-commit would have written and follows new changes until you edit it. **Commit** (`Ctrl+Enter`) commits every listed change; **Discard…** brings the selected file back to the last commit after a confirmation (a new file is deleted). Discarded changes were never committed, so they can't be recovered.
- Switching branches with uncommitted changes asks first: **Commit and switch** commits them on the current branch with the suggested message, **Carry over** keeps them in the working tree on the other branch (git refuses when the two branches differ in one of those files; nothing is changed then), **Cancel** stays. Creating a branch from another branch asks the same; creating one from the current branch keeps the changes as they are.
- Merging a branch and Sync ask to commit first (**Commit and merge**, **Commit and sync**) or cancel. Automatic syncs don't ask: they wait, with the status `Uncommitted changes: commit them to sync`. Publishing a branch pushes only what is committed.
- Closing the window or the workspace commits nothing; the changes stay in the folder for next time.
- Changes from teammates (realtime) are applied as usual and listed as uncommitted with the message `Apply change from <name>`. Tabs with unsaved edits get the conflict bar instead of being overwritten.

Turning the setting back on commits whatever is pending.

### Commit author

| Situation | Author |
| --- | --- |
| Signed in to a server | Your display name and account email |
| Signed out | `GitName` and `GitEmail` from `settings.json` (defaults: your OS user name and `<user name>@localhost`) |

`GitName` and `GitEmail` are not shown in the Preferences window; edit them in `settings.json` in the settings folder (see [Preferences](preferences.md#where-settings-are-stored)).

## Sync

Sync is how a workspace exchanges commits with the PostFree server. A workspace has a remote only when it was opened from, created on or published to a server (File > Server workspaces…). A workspace without one shows `Local only` in the status bar; clicking it opens Server workspaces so you can publish it. See [Collaboration](collaboration.md).

### What Sync does

1. Commits any pending changes (message `Local changes`). With auto-commit off it asks to commit them first instead (see [Committing yourself](#committing-yourself)).
2. Fetches `origin` and merges `origin/<current branch>` into the current branch. A fast-forward is used when possible; otherwise a merge commit is created automatically.
3. If the merge has conflicts, sync stops with the repository mid-merge (see [Conflicts](#conflicts)).
4. Pushes the current branch. If the push is rejected because someone pushed in between, it fetches and merges again and retries once.
5. If the pull brought in changes, the workspace is re-read from disk. Open tabs stay open: clean tabs refresh in place, tabs with unsaved edits get a conflict bar instead of being overwritten.

A branch other than `main` that has never been pushed is not synced: the status says `Local branch <name>: Publish branch to share it`. Publish it from the branch picker.

### When sync runs

| Trigger | Notes |
| --- | --- |
| Workspace > Sync, the toolbar's Sync button, the status bar sync item | Default shortcut `Ctrl+Shift+S`. Conflicts open the conflict window. |
| Opening a workspace | If it has a remote and you are signed in. |
| Every 60 seconds | Auto-sync, while signed in and the server is reachable. |
| Signing in | Syncs the open workspace if it has a remote. |
| A teammate pushes to your current branch | The server notifies the app, which syncs. |
| A pull request is merged on the server into your current branch | The app pulls the result. |

Automatic syncs never open dialogs: errors and conflicts only update the sync status (for example `2 conflicting file(s): Sync to resolve`). Run Sync yourself to resolve them.

### Sync status

The status bar and the toolbar's Sync button show the state: `Local only`, `Not synced yet`, `Syncing…`, `Synced <time ago>`, `Sync failed` or `Conflicts`. The tooltip has the detailed message and the last sync time.

| Message | Meaning |
| --- | --- |
| `Sign in to sync` | The workspace has a remote but you are signed out. |
| `Session expired: sign in again` | The server refused your sign-in. |
| `Pulled; push refused: <reason>` | A branch rule on the server rejected the push; the pull went through. |
| `Read-only (viewer): pulled; local edits stay local` | You are a Viewer of the workspace. |
| `Read-only on main (pull requests required): pulled; edit on a branch` | The workspace requires pull requests for `main`. |
| `Read-only on <branch> (another member's branch): pulled; local edits stay local` | Branches belong to the member who created them. |
| `Sync failed: <message>` | Network or git error. |

### Authentication

Sync uses your server session. The access token of the signed-in account is sent as the git password over HTTP; nothing else is configured. If the server refuses a token that looked valid, the app refreshes it once and retries before reporting `Session expired: sign in again`. Signed-out workspaces don't sync.

## Conflicts

A conflict happens when the same file changed both locally and on the server since the last sync. The merge stops, and a manual Sync opens the **Sync conflicts** window:

| Control | What it does |
| --- | --- |
| Conflicted files | The files still in conflict. Select one to see both versions. |
| Mine (local) / Theirs (server) | The file as committed locally (`HEAD`) and as it arrived (`MERGE_HEAD`). A side that deleted the file shows `(deleted locally)` or `(deleted on the server)`. |
| Keep mine | Resolves the file with your version (deleting it if your side deleted it). |
| Take theirs | Resolves the file with the incoming version. |
| Merge manually… | Opens the merge editor for the file (below). |
| Complete merge | Enabled once every file is resolved. Commits the merge (`Merge remote changes`) and pushes. If new conflicting changes arrived meanwhile, they are added to the list. |
| Abort merge | Drops the merge and returns to your last local commit. Nothing is synced. |
| Later | Closes the window. The merge stays pending; the next Sync reopens it. |

While the merge is pending, auto-commit pauses and the status bar shows the conflicts.

### Merge editor

**Merge manually…** opens a window titled `Merge <file name>`:

- The top shows Mine (local) and Theirs as a diff. Above each differing block is a bar labelled `Change N` with **Accept mine**, **Accept both** (my lines, then theirs) and **Accept theirs**.
- **Result** is the merged text, editable. Blocks you haven't decided use your lines.
- Once you edit the result by hand, the per-block buttons turn off; **Reset result** rebuilds the result from the block choices.
- **Save result** checks that a `.json` file is a valid JSON object, writes it and marks the file resolved.

## Diff view

The same diff view is used everywhere PostFree compares two versions of a file: uncommitted changes, commit changes, file history, Compare with…, Compare branches, pull requests and the merge editor.

The header shows a summary (`N changed, N added, N removed`, or `No differences`) and notes such as `New file.`, `Deleted file.` or `Too large to compare line by line: shown as replaced.` (when the two versions together exceed 16,777,216 characters).

| Toggle | Effect |
| --- | --- |
| Fields | For workspace item files (requests, folders and collections, environments, the workspace file, monitors): a list of changed fields grouped by section, old value above new. On by default for those files. |
| Inline | One column instead of side by side. Remembered across sessions. |
| Previous change / Next change | Jump between change blocks. |

### Fields mode

The fields diff reads both versions as PostFree items and reports changes by name, for example `Headers › Authorization`, `Body › Content`, `Auth › Type`, `Scripts › Pre-request`, `Variables › baseUrl`. Key/value rows are matched by key (headers case-insensitively), so reordering doesn't show as a change.

Values that look secret are never shown: only the word `changed` appears. That covers auth passwords, tokens, client secrets and access tokens, API key values, secret environment variables, and any key containing `auth`, `token`, `secret`, `pass`, `cookie`, `session`, `credential` or `apikey` / `api-key` / `api_key`.

If a version isn't valid JSON (for example it has conflict markers), the text diff shows instead.

### Text mode

Lines are compared with a Myers diff; a modified line highlights the changed words. CRLF and LF line endings compare equal. Unchanged runs collapse to 3 lines of context around each change; a folded run shows `N unchanged lines` and expands on click or `Enter`.

### Keyboard

| Key | Action |
| --- | --- |
| `F7` / `Shift+F7` | Next / previous change (rebindable, see [Keyboard shortcuts](keyboard-shortcuts.md)) |
| `Up`, `Down`, `Home`, `End`, `Page Up`, `Page Down` | Move the current row |
| `Enter` | Expand the folded run at the current row |

Click anywhere in the diff first so it has keyboard focus.

## Changes browser

The changes browser lists changed files on the left (icon by kind: added, modified, deleted, renamed; the item's name and its folder) and the diff of the selected file on the right. There is no staging: a commit takes every change. Only Uncommitted changes has the commit area (message, **Commit**, **Discard…**, see [Committing yourself](#committing-yourself)), and it refreshes itself while open; the other views are read-only. It opens from:

| Command | Compares |
| --- | --- |
| Workspace > Commit…, Workspace > Uncommitted changes… (also the status bar's Uncommitted changes item) | The working tree against the last commit. New files, including ones in new folders, are listed. |
| A commit in Workspace > History… | The commit against its first parent. |
| Workspace > Compare branches… | What the source branch would bring into the target branch since they diverged. Starts with the current branch → `main`; two pickers change them. |
| A pull request's Files changed tab | See [Pull requests](pull-requests.md). |

> [!NOTE]
> In the working tree a file that was moved but not committed yet shows as deleted plus added. Committed moves are shown as renames.

## History

| Command | Shows |
| --- | --- |
| Workspace > History… (toolbar History button) | The last 200 commits of the workspace. Selecting one shows its changed files. |
| Request > Request history…, History… on a sidebar item or tab | The commits that touched that request, folder or environment file, each version diffed against the one before it. |
| Request > Compare with…, Compare with… on a tab | The same list with **Compare with the current file** turned on: each version diffed against the file as it is now. |

In a file's history, **Restore this version** overwrites the current file with the selected version, reloads the item (replacing unsaved edits in its tab) and records the restore as a change, which is auto-committed like any edit.

> [!NOTE]
> File history looks the file up by its current path; versions from before a rename or move show as missing.

## Blame

Request > Blame (or Blame on a tab's context menu) opens `Blame: <name>` for the open request, folder or environment, as committed at `HEAD`:

- Each line shows its number and text; the first line of each block shows the author, how long ago and the commit summary. Lines from the same commit share a tint. Hover for the full commit, author, email and date.
- **Field history** lists each top-level field of the item (URL, Headers, Body and so on) with the most recent commit that changed any of its lines.
- Click a line or a field to open that commit's changes with this file selected.

A file that isn't committed yet shows `This file isn't committed yet.`

## Branches

The current branch shows in the status bar. Click it (or Workspace > Branches > Switch branch…, `Ctrl+Alt+B`) to open the branch picker; Workspace > Branches > New branch… (`Ctrl+Shift+B`) opens it on the new-branch form.

The picker lists local branches (current first) and, for server workspaces, branches that exist only on the server. Each row shows the owner (server workspaces), ahead/behind counts against its upstream (`↑2 ↓1`), `not published` or `on server`. Type in **Find or create a branch…** to filter; `Up`/`Down` move, `Enter` switches (or starts a new branch when nothing matches).

| Action | What happens |
| --- | --- |
| Switch (click a row or `Enter`) | Pending edits are committed on the current branch (with auto-commit off you choose: commit, carry over or cancel), then the other branch is checked out and the workspace re-read. Tabs with unsaved edits stay open as drafts; you are asked first. Items that don't exist on the other branch are marked deleted in their tabs; saving recreates them. A server-only branch gets a local tracking branch. |
| New branch | Name it (no spaces, must be unique) and pick **From** (default: the current branch). **Create and switch** commits pending edits and checks the new branch out. |
| Merge into current | Merges that branch into the checked-out one, after a confirmation. See [Merging branches](#merging-branches). |
| Publish (server workspaces) | Pushes the branch to the server and tracks it. Teammates and the server only see published branches. |
| Rename | Renames the local branch. In a server workspace a published branch is published under the new name and the old name is deleted on the server. |
| Delete | Deletes the branch after a confirmation; in a server workspace a published branch is also deleted on the server. Commits only on that branch are lost. |

Rules shown on the buttons (disabled buttons explain why in their tooltip):

- `main` can't be renamed or deleted, and the current branch can't be deleted.
- In a server workspace a branch belongs to the member who created it: only its owner can rename, delete or publish it. `main` belongs to the workspace owners.
- Merge into current needs push rights on the current branch. When the workspace requires pull requests, `main` takes changes through pull requests only.
- In a workspace without a server you own every branch, and there is no Publish.

## Merging branches

Merging a branch into the current one (from the branch picker, or a local pull request) first commits pending edits (with auto-commit off it asks), then:

- If the current branch has nothing new, it fast-forwards.
- Otherwise it creates a merge commit, `Merge branch '<source>' into <current>` (pull requests use their own message).
- On conflicts the Sync conflicts window opens. Here **Complete merge** commits the merge without pushing; **Abort merge** returns to the last commit.

After the merge the workspace is re-read from disk.
