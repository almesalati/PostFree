# Administration

Server administrators are accounts in the server-wide `Admin` role. They manage accounts, see and manage every workspace, and choose who may sign up. Workspace roles (`Viewer`, `Editor`, `Owner`) are separate: being an admin doesn't make you a member of any workspace, but the admin endpoints work on every workspace.

## The first admin

The server provisions a root admin at every startup from configuration:

| Setting | Effect |
| --- | --- |
| `Admin:Email` | The admin account's email. Leave unset for a server without a configured admin. |
| `Admin:Password` | Used to create the account when it doesn't exist yet. Required in that case. |
| `Admin:ResetPassword` | `true` resets the account's password to `Admin:Password` and clears any lockout, on every start. |

At startup the server:

1. Creates the `Admin` role if it doesn't exist.
2. On the first start that has the settings table, sets the registration mode: `AdminOnly` if `Admin:Email` is set, `Open` if not. After that, only admins change it.
3. If `Admin:Email` is set:
   - no account with that email: creates it with `Admin:Password` (startup fails if the password is missing or rejected by the password rules);
   - the account exists: leaves its password alone, unless `Admin:ResetPassword` is `true`;
   - adds the account to the `Admin` role if it isn't already.

Provisioning is idempotent, so the settings can stay in place. Setting `Admin:Email` to an account that registered earlier is also a way to make that account an admin.

With Docker compose, the settings are the `Admin__Email`, `Admin__Password` and `Admin__ResetPassword` environment variables; see [Deploy](deploy.md#configuration).

> [!NOTE]
> The registration default is decided only once. Adding `Admin:Email` to a server that already started without it creates the admin but leaves sign-up `Open`; switch it in the admin settings.

## Sign-up policy

| Mode | Behaviour |
| --- | --- |
| `Open` | Anyone who can reach the server can create an account with `POST /auth/register` (the app's **Create a new account** option). |
| `AdminOnly` | `POST /auth/register` is refused with 403 "Registration is disabled; ask the server admin." Admins create accounts. Existing accounts keep working. |

Admins can create accounts in either mode. The mode is stored in the database and takes effect immediately.

## How admin rights and account status are checked

Every authorization decision, for the REST API, git and the realtime hub, also checks the account in the database:

- the account must still exist and must not be disabled;
- the `Admin` policy is satisfied by membership of the `Admin` role in the database, not by claims in the token.

The result is cached per user for 30 seconds. Changes made through the admin endpoints clear the cache entry immediately, so promoting, demoting, disabling or deleting an account takes effect on the next request. The same check records `LastSeenAt`, which is therefore accurate to about 30 seconds.

Non-admins get 403 from every `/admin` endpoint; anonymous callers get 401.

## The Server administration window

Admins open it from **Workspace** > **Server administration…** in the app. The command is shown only when the signed-in account is an admin; the window closes if the account signs out or loses the role. It has six sections, each with a **Refresh** button and its own inline error line.

### Overview

Shows the **Server** URL (with a copy button), **Signed in as**, the server **Version** and **Uptime**, and these counts:

| Card | Counts |
| --- | --- |
| Users | All accounts. |
| Admins | Accounts in the `Admin` role. |
| Disabled users | Disabled accounts. |
| Workspaces | All workspaces. |
| Monitors | Monitors defined on `main` across all workspaces. |
| Public mocks | Hosted mocks that are both enabled and public. |

The version is the server assembly's informational version; uptime counts from the server process start.

**Health and resources** updates every 5 seconds while the Overview is shown (and not while another section or no window is):

| Row | Shows |
| --- | --- |
| Database | `OK` and the time to open a connection, or the error (in red). |
| Disk free (data) | Free and total space of the volume holding the repositories; red under 10 % free. |
| Memory, GC heap | The server process's working set; the managed heap and the gen 0 / 1 / 2 collection counts. |
| Threads, CPU time | Process threads (and those in the thread pool); CPU time used since the process started. |
| Requests, Server errors | Requests and 5xx answers in the last minute and since start. Errors are red when there were any in the last minute. |
| Realtime connections | Open realtime hub connections. |

**Realtime connections** lists each open hub connection: the user, the workspaces it joined, when it connected and its address. One user with two apps open is listed twice.

### Users

A paged list (50 per page) with the columns **Email**, **Name**, **Role**, **Status** (Active or Disabled), **Last seen** and **Workspaces** (number of memberships). Your own account is marked "(you)". **Search by email or name** filters as you type (case-insensitive substring of the email or display name).

For the selected user:

| Action | What it does |
| --- | --- |
| **Save name** | Sets the display name (at most 100 characters; empty clears it). |
| **Make admin** / **Remove admin** | Adds or removes the `Admin` role. |
| **Disable** / **Enable** | Disabling locks the account out indefinitely, invalidates its refresh tokens, refuses its existing access tokens on the next request, and closes its realtime connections. Enabling clears the lock and the failed sign-in count. Data and memberships stay. |
| **Reset password…** | Sets a new password, typed or made with **Generate** (20 random characters with upper case, lower case, digits and symbols). The password is shown once with a **Copy** button. Resetting also invalidates the user's refresh tokens. |
| **Delete…** | Deletes the account after confirmation. Its memberships and the branches it owns are removed; its pull requests and comments stay. |

**New user** opens a form with **Email**, **Display name (optional)**, **Password** (with **Generate**) and **Administrator**. After **Create user**, the password is shown once to copy and share.

The server refuses, with 409:

- demoting, disabling or deleting your own account (the window also disables those buttons for your own row);
- demoting, disabling or deleting the last active admin;
- deleting a user who is the only owner of a workspace. The error lists those workspaces; add another owner or delete them first.

Password rules come from ASP.NET Core Identity; when a password is rejected, the error shows Identity's reasons.

### Workspaces

Lists every workspace on the server with **Name**, **Owner** (the first owner by email), **Members** and **Size** (the size of its bare repository on disk). Hovering the name shows the creation date.

For the selected workspace:

- **Add member**: the email of an existing account and a role. Fails if no account has that email or the user is already a member.
- Each member row has a role selector (**Change role**) and **Remove member**. The last owner can't be demoted or removed.
- **Delete…** deletes the workspace from the server: its git history, members, invites, mocks and monitors. You confirm by typing the workspace name. Local copies in the apps stay on disk.

The selected workspace also shows its repository: **Repository** (bare repo size), **Mirror** (the server's working copy for hosted mocks and monitors), **Last commit** (newest commit on any branch), **Branches** and **Objects** (loose objects and pack files). **Run git gc** runs `git gc` on the server: it packs loose objects and prunes old unreachable ones, and says the size before and after. Pushes and merges to that workspace wait while it runs; it stops after `Git:GcTimeoutSeconds` (default 300).

> [!NOTE]
> The size column walks every bare repository each time the list loads.

### Logs

The server's recent log: the newest 500 entries that match the filters, then new ones live as the server logs them. The server keeps the last `Logs:Capacity` entries (default 5,000) in memory, so the log starts again when it restarts; the levels it records follow `Logging:LogLevel` ([Deploy](deploy.md#configuration)).

- Columns: **Time** (local, to the millisecond), **Level** (warnings and errors in red), **Category** (the last part; hover for the full logger name) and **Message** (first line; an exception's first line in brackets).
- The level chips **All**, **Info**, **Warning** and **Error** set the minimum level. **Category** and **Search messages and exceptions** filter as you type (case-insensitive substrings).
- **Load older** fetches the previous 500 matches. The list keeps at most 10,000 entries; the oldest drop off.
- **Follow** (the down-arrow toggle, on by default) scrolls to new entries. **Pause** holds new entries, counting them ("12 new"); **Resume** adds them.
- The line above the list says how many entries match and whether live updates work (**Live**). After a dropped connection the list catches up with what was logged meanwhile.
- Selecting an entry shows its details below: time, level, category and event, trace id, scope, the full message and the exception with its stack trace. **Copy the entry** copies them.
- **Export** writes the listed entries to a text file.

Secrets are masked by the server before an entry is stored: authorization header values, tokens, passwords and API keys in query strings, connection strings, headers and JSON, and passwords in URLs show as `***`.

### Files

A read-only view of the server's data: **repos** (the bare repository of each workspace, `{id}.git`) and **mirrors** (their working copies, `{id}`), with the workspace name next to each folder. Click the breadcrumb to go back, double-click or Enter to open a folder, Backspace or **Up** for the parent.

Selecting a file shows its size and date and, for text files, a read-only preview of the first 512 KB (JSON and XML highlighted). Binary files and git objects aren't shown: a git object's type and size, or "Git pack file", are given instead. **Download** saves the file where you choose.

The server only serves paths inside those two folders: absolute paths, `..` and symbolic links are refused (a link is listed but not opened), and config and key files (`appsettings*`, `.env`, key ring files, `*.pem`, `*.key`, `*.pfx` and the like) are never listed. The Data Protection key ring isn't reachable.

### Settings

**Registration** chooses the sign-up policy: **Open** ("Anyone who can reach the server can register from the sign-in dialog.") or **Admin only** ("Self-registration is refused; admins create accounts under Users → New user. Existing accounts keep working."). Changes apply at once; if saving fails, the choice reverts.

## Admin endpoints

All under `/admin`, all requiring the `Admin` policy. Request and response shapes are in the [REST API reference](rest-api.md#administration).

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/admin/stats` | Overview counts, version and start time. |
| GET | `/admin/users?search=&skip=0&take=50` | Page of users (`take` 1 to 200). |
| POST | `/admin/users` | Create a user, optionally as admin. |
| PATCH | `/admin/users/{userId}` | Change display name, admin role or disabled state. |
| POST | `/admin/users/{userId}/password` | Set a new password. |
| DELETE | `/admin/users/{userId}` | Delete a user. |
| GET | `/admin/workspaces` | Every workspace with owner, member count and repository size. |
| DELETE | `/admin/workspaces/{id}` | Delete a workspace, its repository and its mirror. |
| GET | `/admin/workspaces/{id}/members` | Members of any workspace. |
| POST | `/admin/workspaces/{id}/members` | Add an existing user by email. |
| PUT | `/admin/workspaces/{id}/members/{userId}` | Change a member's role. |
| DELETE | `/admin/workspaces/{id}/members/{userId}` | Remove a member. |
| GET | `/admin/settings` | Current registration mode. |
| PUT | `/admin/settings` | Set the registration mode. |
| GET | `/admin/logs?level=&category=&search=&since=&afterId=&beforeId=&take=200` | Recent server log entries (`take` 1 to 1000). |
| GET | `/admin/files?path=` | List a folder of the data root. |
| GET | `/admin/files/content?path=` | A file's metadata and text preview. |
| GET | `/admin/files/download?path=` | Download a file. |
| GET | `/admin/health` | Database, disk, process, request and realtime figures. |
| GET | `/admin/connections` | Open realtime connections. |
| GET | `/admin/workspaces/{id}/repo` | Repository size, last commit, branches, objects. |
| POST | `/admin/workspaces/{id}/gc` | Run `git gc` on the repository. |

The live log uses the realtime hub's `WatchServerLog` method; see [Realtime](realtime.md#server-log-admins).

## Lockout recovery

If the admin password is lost, or the admin account is locked out after failed sign-ins:

1. Set `Admin:Email` to the admin's email, `Admin:Password` to a new password and `Admin:ResetPassword` to `true` (with compose: `Admin__Email`, `Admin__Password`, `Admin__ResetPassword: "true"`).
2. Restart the server. It resets the password, clears the lockout and the failed sign-in count, ensures the `Admin` role, and logs a warning.
3. Sign in, then remove `Admin:ResetPassword`. While it is set, the password is reset on every start.

An empty `Admin:ResetPassword` counts as off. If it is `true` without `Admin:Password`, startup fails.

Clearing the lockout also re-enables the account if another admin had disabled it. Pointing `Admin:Email` at an email with no account is another way back in: it creates a fresh admin.

There is no emailed password reset: the server doesn't send email.
