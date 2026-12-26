# Collaboration

PostFree works without a server. To share workspaces with a team, sign in to a PostFree server: the workspace stays a git repository on your disk, the server becomes its remote, and teammates who have the same workspace open see each other's changes as they save. Running a server is covered in [Server overview](../server/index.md) and [Deploy](../server/deploy.md).

## Signing in

Open the sign-in dialog from any of these:

- **Workspace** > **Sign in…**
- the account button in the status bar (it shows **Signed out** while you aren't signed in)
- the **Sign in** card on the welcome screen, which continues to the **Server workspaces** window once you are signed in

The **Sign in to a PostFree server** dialog asks for:

| Field | Notes |
| --- | --- |
| **Server** | The server's base URL, for example `http://localhost:8080` or your team's `https://` address. The last server you used is remembered. |
| **Email** | Your account email. |
| **Password** | Your password. |
| **Create a new account** | Registers the account first, then signs in. Shows **Display name (optional)**. |

The button reads **Sign in** or **Create account**. Errors appear in the dialog:

| Message | Cause |
| --- | --- |
| `Wrong email or password.` | The server rejected the credentials (also for a disabled account). |
| `Can't reach {server}: …` | The server address is wrong or the server is down. |
| `{server} did not respond.` | No answer within 20 seconds. |
| `… Registration is disabled; ask the server admin.` | The server only lets admins create accounts. Ask an admin for an account. |

Once signed in, the status bar shows your display name (or email) and the server address. Sign out with **Workspace** > **Sign out**.

### Where the session is kept

The app keeps you signed in across restarts by storing the server URL, a refresh token and your last known profile in `session.bin` in the app data folder (`PostFree.Avalonia` under your user's application data folder, or the folder in the `POSTFREE_APPDATA` environment variable). The contents are protected with the operating system's secret store:

| OS | Protection |
| --- | --- |
| Windows | DPAPI, for the current user. |
| macOS | The Keychain (`security`), service `PostFree`. The file holds only a reference to the Keychain entry. |
| Linux | libsecret (`secret-tool`), service `PostFree`. The file holds only a reference. |

If no secret store is available, the session isn't saved and you stay signed in only until the app closes. Access tokens are kept in memory only. Signing out deletes `session.bin` and its secret-store entry. A session file from another user or machine can't be read; the app then starts signed out.

### Connection status

The app never waits for the server at startup. While signed in it checks the session in the background and shows problems in the status bar; clicking the message opens the sign-in dialog.

| Status bar message | Meaning |
| --- | --- |
| `Server unreachable: working offline` | Keep working; changes sync when the server is back. |
| `Session expired: sign in again` | The server refused the session even after a refresh. You are signed out. |
| `Account disabled: ask the server admin` | An admin disabled your account. You are signed out. |

While signed in, a workspace linked to the server syncs automatically every 60 seconds (Preferences > General > Git changes the interval). See [Git](git.md) for syncing and conflicts.

## Server workspaces

**File** > **Server workspaces…** or **Workspace** > **Server workspaces…** opens the **Server workspaces** window (you are asked to sign in first if needed). Clicking the account button in the status bar while signed in opens it too.

The left side lists the server workspaces you belong to, with your role in each.

| Control | What it does |
| --- | --- |
| **Open** | Clones the selected workspace into your `PostFree` folder (in your user profile, `PostFree/<workspace name>`) and opens it. If you cloned it before, it opens that copy instead. Enter does the same. |
| **Open in…** | Same, but asks for the parent folder. |
| **Leave** | Leaves the workspace after confirmation. Your local copy stays on disk. |
| **Refresh** | Reloads the list. |
| **New server workspace** with **Create** | Creates a workspace on the server, creates a new local workspace for it in your `PostFree` folder, pushes it and opens it. |
| **Publish current workspace: {name}** | Creates a server workspace from the open local workspace, sets it as the `origin` remote and pushes. The open workspace's local pull requests are uploaded too. Available when the open workspace has a git repository but no remote. |
| **Invite code** with **Redeem** | Joins a workspace with an invite code someone sent you. Then select it and **Open** it to get a local copy. |

If you open a server workspace that nobody has pushed to yet, the app creates the workspace layout, commits it and, if you are an Editor or Owner, pushes it.

The app remembers which local folder belongs to which server workspace (in its `settings.json`), so opening that folder later connects it to the server again.

### Owners: members, invites and settings

When you select a workspace you own, the right side shows its management tools. For other workspaces it shows "Select a workspace you own to manage its members and invites. Other workspaces are managed by their owners."

| Control | What it does |
| --- | --- |
| **Require pull requests for main** | When on, Editors change `main` only through pull requests, merged by the workspace owners. |
| **Members** | Email, name and role of every member. Change a role in the role column; the change is saved at once and reverted if the server refuses it. The delete button removes the member after confirmation. |
| **Invites** | Pick the role the invite grants and click **Create invite**. The new code appears with a copy button. The list shows open invites with **Code**, **Role** and **Expires**, and buttons to copy or revoke each. |

Invite codes are single-use and expire after 7 days. Send the code to the person; they paste it under **Invite code** and click **Redeem**.

Roles:

| Role | Can |
| --- | --- |
| `Viewer` | Open, pull and read the workspace, see who is online, comment on pull requests. Their changes stay local. |
| `Editor` | Everything a Viewer can, plus push, share live edits, open pull requests, and manage hosted mocks and run monitors. |
| `Owner` | Everything, plus members, invites, workspace settings, renaming and deleting, and merging into `main`. |

The full rules, including branch ownership, are in [Workspaces and git](../server/workspaces.md). Pull requests are covered in [Pull requests](pull-requests.md).

## Realtime collaboration

When you are signed in and the open workspace is linked to a server workspace, the app connects to the server's realtime hub.

### Who's online

The toolbar shows up to three avatars of teammates who have this workspace open (initials on a color that is the same for a user on every machine), then `+n` for the rest. Hover an avatar to see the name and what they are viewing ("Viewing {item}" or "Online").

Next to the avatars, and in the status bar, a status pill shows the connection:

| Status | Meaning |
| --- | --- |
| **Live** | Saved changes are shared with teammates. |
| **Read-only** | You are a Viewer: you see teammates' changes; yours stay local. |
| **Reconnecting** | The connection dropped; the app reconnects on its own. |
| **Offline** | Not connected. Changes are shared on the next sync. |

Teammates also show up where they are working:

- avatars on the sidebar row of the request or folder they have open, and on its tab;
- a banner in the open request or folder: "{Name} is also viewing this request — changes are shared when either of you saves".

The app reports the item in your selected tab as what you are viewing.

### Live updates

On the default branch, saved changes travel between open apps without waiting for a sync:

- When you save, create, rename, move or delete a request, folder, collection, environment or monitor, the change is sent to teammates about a quarter of a second after the last write to that file.
- When a teammate does the same, your app writes their version of the file. Tabs without unsaved edits refresh; a tab with unsaved edits shows the conflict bar instead of losing your work.
- Each applied change is also committed locally as "Apply change from {name}", so the next sync merges identical changes cleanly.
- When someone pushes to the branch you have checked out, or merges a pull request into it, the app pulls right away. Branch and pull request lists refresh when they change on the server.

Live edits are shared only while you are on the default branch; on other branches, changes travel through git (push and pull requests). Changes made while offline aren't queued; teammates get them through the next sync. Incoming files are checked before they are written: only well-formed item files under the workspace's item folders are accepted.

How the hub works is documented in [Realtime](../server/realtime.md).

## What is sent to the server

| Sent | Not sent |
| --- | --- |
| Your email and password when signing in or creating an account. | The `.postfree/` folder of the workspace, ever. The app excludes it from git in every repository, whatever the committed `.gitignore` says. |
| The committed workspace files when syncing: `workspace.json` and the files under `collections/`, `environments/` and `monitors/`. | Secret values. Secret environment variables are stored empty in the shared environment file; their values live in `.postfree/`. |
| Live item edits: the content of a saved item file, or a delete or move, to teammates through the realtime hub. | Cookies, drafts, response history and other local state, which also live in `.postfree/`. |
| Presence: which request or folder you have selected. | Anything from the app data folder, such as your session and settings. |

Git authenticates to the server with your current access token as the password; it is never written into the repository.

Hosted mocks and monitors run on the server from what was pushed to `main`, so a monitor that needs a secret fails on the server unless the value is moved into a shared variable. See [Hosted mocks and monitors](../server/mocks-and-monitors.md) and [Local state](../workspace-format/local-state.md).

## Server administration

Accounts in the server's `Admin` role also see **Workspace** > **Server administration…**, which manages users, every workspace and the sign-up policy. See [Administration](../server/administration.md).
