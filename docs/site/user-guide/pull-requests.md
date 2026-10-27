# Pull requests

A pull request proposes merging one branch into another. Its target branch's owner reviews and merges it. Pull requests work in every workspace:

| Workspace | Where pull requests live | Who may do what |
| --- | --- | --- |
| Linked to a server (and you are signed in) | On the server, shared with every member, updated live | Ownership and roles enforced by the server |
| Local (no server) | `.postfree/pulls/<number>.json` in the workspace, never committed | You own every branch and can do everything |

A server workspace while you are signed out has no pull requests: opening them says `Sign in to see the pull requests of this server workspace.`

For the server side (storage, permissions, the merge endpoint) see [Server workspaces](../server/workspaces.md). For branches see [Git](git.md#branches).

## Opening the Pull requests window

- Workspace > Pull requests… (default shortcut `Ctrl+Shift+R`), or the toolbar's Pull requests button.
- Workspace > New pull request… opens the window and starts a new pull request.

The window lists pull requests on the left and the selected one's detail on the right.

| Control | Options |
| --- | --- |
| State tabs | `Open N`, `Merged N`, `Closed N` (with counts) |
| Scope | `Everyone`, `Created by me`, `Review requested (targets I own)` |
| Refresh | Reloads the list |

Each row shows the title, `source → target`, the author's initials, `#N opened … by …` (or merged / closed and when), the state and the comment count. The list is sorted by last update. In a server workspace, changes made by teammates appear without refreshing.

## Creating a pull request

Click **New pull request**. The dialog has:

| Field | Default |
| --- | --- |
| Merge `<source>` into `<target>` | Source: the current branch. Target: `main` (or the first other branch when the source is `main`). |
| Title | The first line of the source branch's last commit message, until you type your own. Required. |
| Description | Optional (`What changes and why (optional)`). |

Source and target must differ. In a server workspace the source branch must be published first: the dialog shows **Publish the branch first** with a **Publish branch** button, and **Create pull request** stays disabled until it is.

A typical flow: create a branch from the branch picker, edit and save (with auto-commit on, each save is committed on the branch), then create the pull request.

## Reviewing a pull request

The detail header shows the state, the title and `<author> wants to merge <source> into <target>`. Three tabs:

| Tab | Content |
| --- | --- |
| Conversation | The description, the comments, a comment box and the merge panel. |
| Commits | The commits the pull request brings in, newest first, with author, date and short sha. |
| Files changed | The changes browser: changed files and the diff of each, with the field-level view for requests and other items. See [Git](git.md#diff-view). |

What is compared:

- Open pull request: what the source branch brings in since it left the target (a diff against their merge base). In a server workspace both branches are read from the server's copy after a fetch (one fetch serves the next 15 seconds), and pending local edits are committed first.
- Merged pull request: what the merge commit brought in. A squash merge shows its single commit.

### Comments

Type in **Leave a comment** and click **Comment**. Comments show the author, how long ago and the text. There are no approvals, review states or line comments; the conversation is a flat list of comments.

## Merging

The merge panel on the Conversation tab checks whether the pull request can be merged, without touching your working tree:

| Message | Meaning |
| --- | --- |
| `No conflicts: merges cleanly` | Ready to merge. |
| `No conflicts: merges cleanly (fast-forward possible)` | The target has nothing the source lacks. |
| `<target> already has everything from <source>` | Nothing to merge. |
| `N conflicting file(s): update the branch to resolve them` | The conflicting paths are listed below. |

The refresh button next to it (**Check again**) runs the check again.

**Merge** is enabled only for the owner of the target branch, when there is something to merge and no conflicts. Options:

| Option | Effect |
| --- | --- |
| Merge commit | Keeps the branch's commits and adds a merge commit. |
| Squash and merge | One commit on the target with the merged result. Server workspaces only. |
| Delete the branch | Deletes the source branch after merging. Only the branch's owner can, and never `main`. |

How the merge is done:

- **Server workspace**: the server merges on its copy of the repository. A merge commit is always written, even when a fast-forward was possible, so merged pull requests stay visible in history. If the target moved and the merge now conflicts, you see `Not merged: …` and the check runs again. When the target is your checked-out branch, the app pulls the result.
- **Local workspace**: the app switches to the target branch (asking about unsaved tabs first), merges the source with the message `Merge pull request #N from <source>` plus the title, and records the pull request as merged. The local merge fast-forwards when the target has no commits of its own. If the merge conflicts, the Sync conflicts window opens; closing it without completing leaves the pull request open.

### Update branch

When the merge check finds conflicts, the pull request's author gets **Update branch**: the app switches to the source branch, merges the target into it and opens the Sync conflicts window to resolve the conflicts (see [Git](git.md#conflicts)). In a server workspace the updated branch is then pushed. Afterwards the merge check runs again.

## Closing and reopening

**Close** closes an open pull request without merging; **Reopen** reopens a closed one. Both are available to the author and to the target branch's owner. A merged pull request can't be closed or reopened.

## Publishing a local workspace

When you publish a local workspace to a server (Server workspaces), its open local pull requests move to the server: their branches are pushed, each pull request is created there and its comments are re-posted under your account. The local files stay in `.postfree/pulls/` but are no longer shown.
