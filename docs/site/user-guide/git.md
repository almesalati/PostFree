# Git

Every PostFree workspace is a git repository. The app commits your edits for you (or lets you commit them yourself), syncs with the collaboration server when the workspace is linked to one, and gives you history, diffs, blame, branches and merges without leaving the app. You never need a git client, but the folder is an ordinary repository and any git tool can read it.

## The workspace repository

When a workspace opens, PostFree makes sure its folder is a git repository:

- A folder that is not a repository yet is initialized on branch `main`, and everything in it becomes the `Initial commit`.
- `core.autocrlf` is turned off for the repository, so the bytes on disk are the committed bytes (workspace files are written with LF line endings on every OS).
- The local state folder `.postfree/` (secrets, drafts, cookies, response history, local pull requests) is added to the repository's `.git/info/exclude`, so it is never staged, whatever the committed `.gitignore` says. See [Local state](../workspace-format/local-state.md).

If git can't be used (for example the folder is not writable), the status shows `Git unavailable: …` and the git features stay off for that workspace.

## Auto-commit

By default you never commit by hand. Every change PostFree writes to the workspace (saving a request, renaming, moving, deleting, editing environments or monitors, importing, restoring an old version, a change applied from a teammate) is recorded, and about 2 seconds (Preferences > General > Commit delay) after the last change in a burst everything is committed as one commit:

- One change: the commit message is that change, for example `Save 1 item` or `Delete environment Staging`.
- Several changes: the message is `<first change> and N more`, followed by a bulleted list of every change.

The commit stages everything in the working tree (except `.postfree/`). Auto-commit is skipped while a merge is in progress, so conflict markers are never committed.

When you close the window or switch workspaces, pending changes are committed right away so nothing in that window is lost.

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
| Signed out | Preferences > General > Git > **Commit author name** and **Commit author email** (empty by default: `user.name` and `user.email` from your git config, else your OS user name and `<user name>@localhost`) |

## Source Control pane

**View > Panels > Source control** (`Ctrl+Alt+G`, also Workspace > Source control) opens the Source Control pane, a tab next to Collections in the sidebar area. Like any pane it can be dragged, floated or docked elsewhere. From top to bottom:

| Part | What it shows and does |
| --- | --- |
| Branch | The current branch and where it stands against the server: `Up to date`, `2 to push`, `1 to pull`, `Not published` or `Local only`. **Sync**, **Fetch** (updates what the app knows about the server without changing your files, so the pull count is current) and **History** (the [history graph](#history-graph)). |
| Conflicts | Shown while a merge, revert or cherry-pick waits for its conflicts: **Resolve…** opens the conflict window, **Abort** returns to the last commit. |
| Changes | Every uncommitted file: the change letter (A added, M modified, D deleted, R renamed), the item's name and folder, and the changed line counts (`+3 −1`). Check the files to commit; the header box checks or unchecks them all. Double-click a file, or its **Show changes** button, to open its diff. Right-click for **Discard…**. The header buttons discard the checked files and stash every change. |
| Recent commits | The latest commits of the branch; click one to see what it changed. |
| Stashes | Changes put aside (see [Stashes](#stashes)). |
| Tags | See [Tags](#tags). |
| Commit box | With auto-commit off: the message (prefilled with what auto-commit would have written, following new changes until you edit it), **Amend last commit**, **Undo last**, and **Commit** (`Ctrl+Enter`), which commits only the checked files. With auto-commit on, a note says edits are committed for you. |

Line counts are computed for up to 500 changed files; above that the rows show no counts.

![The Source Control pane with two changed requests checked and a commit message typed](../images/user-guide/source-control.png)

### Selective commit, amend and undo

- **Commit** takes the checked files only; the others stay uncommitted for a later commit.
- **Amend last commit** replaces the last commit with one holding its changes plus the checked files, under the message in the box (ticking it fills in the last commit's message). The original author is kept.
- **Undo last** takes the last commit back: its changes return as uncommitted files and its message goes into the box.
- Amend and Undo are refused once the commit is on the server (`The last commit is already synced…`): teammates may already have it. Revert it instead (see [History graph](#history-graph)).
- With auto-commit on, Undo last is off (the changes would be committed again at once).

### Stashes

A stash puts every uncommitted change aside (new files too) and brings the files back to the last commit, for example to switch to other work without committing half-done edits.

| Action | Where | What happens |
| --- | --- | --- |
| Stash | The Changes header's stash button | Asks for an optional message, then stashes. The workspace is re-read. |
| Show | A stash's first button | Opens its changes against the commit it was made on. |
| Pop | A stash's second button | Brings the changes back and removes the stash. |
| Apply | A stash's third button | Brings the changes back and keeps the stash. |
| Drop | A stash's last button | Deletes the stash after a confirmation. Its changes are lost. |

Pop and Apply refuse, changing nothing, when the stash would overwrite uncommitted changes or conflicts with the files as they are; commit or discard first. Stashes are local: they are never synced.

### Tags

Tags name a commit, typically a release (`v1.2.0`). The pane lists them with the commit they point at.

- **+** in the Tags header tags the last commit; **New tag here…** in the history graph tags any commit. A name can't contain spaces. An optional message makes an annotated tag (who tagged it, when and why).
- **Publish** (server workspaces) pushes the tag to the server. Tags are not pushed by Sync.
- **Delete** removes the tag; in a server workspace you choose **Here only** or **Here and on the server**.

## Change marks in the sidebar

Requests, folders and collections whose file changed since the last sync show a letter after their name: **A** added, **M** modified, **D** deleted, **R** renamed (in the same colours as the changes list). Folders and collections above a changed item show a dot. Hover a mark for what it means.

"Since the last sync" covers commits not pushed yet as well as uncommitted edits, so marks also show with auto-commit on until Sync pushes the changes. In a workspace without a server the marks show uncommitted changes only.

The status bar's branch item shows the same counts as the pane: `↑2` commits to push, `↓1` to pull.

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
| Every 60 seconds | Auto-sync, while signed in and the server is reachable. Preferences > General > Git changes the interval or turns it off. |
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

For workspace item files (requests, folders and collections, environments, the workspace file, monitors) the header names the item (a request with its method and URL) and says what happened: `New request`, `Deleted environment`, or what changed, for example `3 changes: URL, 1 header added, Body`. **Changes** and **JSON** switch between the field-by-field view (the default for those files) and the file's text.

The JSON view, and any other file, shows a line summary (`3 lines changed, 1 added`, or `No differences`) and notes such as `New file.`, `Deleted file.` or `Too large to compare line by line: shown as replaced.` (when the two versions together exceed 16,777,216 characters).

| Control | Effect |
| --- | --- |
| Changes / JSON | Item files: the changes field by field, or the file's text line by line. |
| Inline | JSON view: one column instead of side by side. Remembered across sessions. |
| Previous / Next | JSON view: jump between change blocks. |

### Changes view

Each changed field is one row, `old → new` (old tinted red, new green); the fields of a list (`Headers`, `Params`, `Variables`, `Examples`, `Body`, `Auth`, `Scripts`) sit under its name. A field only on one side says `added` or `removed`. A multi-line value changed on both sides (a body, a script) shows as its own line diff. Key/value rows are matched by key (headers case-insensitively), so reordering doesn't show as a change.

An added or deleted item reads as a summary: its values only, untinted, without settings left at a new item's defaults (`Kind` HTTP, `Auth` Inherit, `Body` None); the **JSON** view shows the whole file.

Values that look secret are never shown: only `changed, hidden` appears. That covers auth passwords, tokens, client secrets and access tokens, API key values, secret environment variables, and any key containing `auth`, `token`, `secret`, `pass`, `cookie`, `session`, `credential` or `apikey` / `api-key` / `api_key`.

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

![The changes browser: changed requests on the left, the URL, param and header changes of one on the right, and the commit message below](../images/user-guide/git-changes.png)

## History graph

Workspace > History… (the toolbar's History button, or History in the Source Control pane) opens the history graph:

- The newest 1,000 commits of every branch, server branch and tag, newest first, drawn as a graph: each line is a branch, forks and merges curve between lanes, a ring marks a merge commit.
- Badges show what points at a commit: local branches, server branches (`origin/…`, grey) and tags (amber). The checked-out branch is bold.
- Under each summary: the author, how long ago and the short sha. Hover a row for the full message.
- **Current branch** limits the graph to the current branch's history; the search box filters by message, author, email, sha prefix, branch or tag (a filtered list has no lanes).
- Selecting a commit shows its full message, author and email, date and sha (selectable), and its changed files with their diffs.

| Action | Where | What happens |
| --- | --- | --- |
| Branch here | Button, context menu | Creates a branch at the commit and switches to it. |
| Tag | Button, context menu | Tags the commit (see [Tags](#tags)). |
| Cherry-pick | Button, context menu | Applies the commit's changes to the current branch as a new commit, after a confirmation. |
| Revert | Button, context menu | Adds a commit to the current branch that undoes the commit, after a confirmation. A merge commit is reverted against its first parent. |
| Compare with now | Button, context menu ("Compare with the current files") | Everything that changed from the commit to the files as they are now. |
| Copy sha | Context menu | Copies the full sha. |
| Reset the current branch here > Keep the changes… | Context menu | Moves the current branch back to the commit; what the later commits changed stays as uncommitted changes. |
| Reset the current branch here > Discard the changes… | Context menu | Moves the current branch back and makes the files that commit (later commits and uncommitted changes are lost). |

Cherry-pick and revert first commit pending edits (with auto-commit off they ask, as a merge does). On conflicts they stop with the conflict window open, as a merge does: **Complete merge** commits, **Abort merge** returns to the last commit. Resetting a branch whose commits are already on the server doesn't remove them there: the next Sync brings them back, so use Revert for those.

![The history graph with two branches, and the changes of the selected commit](../images/user-guide/git-history.png)

## File history

| Command | Shows |
| --- | --- |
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
