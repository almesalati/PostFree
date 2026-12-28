# Remote hosts (SSH)

The **Remote hosts** pane organizes the machines you reach over SSH (and remote desktop): folders, labels, environments, favourites and recents, a reachability dot per host, jump hosts, and saved port forwards (tunnels) you start and stop from the pane.

Hosts and folders are workspace files, so they are versioned and synced with git and shared with teammates like requests. Passwords, key passphrases and the host keys you trust are not: they stay on your computer.

## Opening it

| From | Opens |
| --- | --- |
| The **Remote hosts** tab of the sidebar (View > **Panels > Remote hosts**, `Ctrl+Alt+H`) | The pane. |
| The pane's table button, or Workspace > **Remote hosts > Hosts table** | The [hosts table](#the-hosts-table), a tab for managing many hosts. |
| Workspace > **Remote hosts > New host…** | The host dialog. |
| Workspace > **Remote hosts > New folder…** | A new top-level folder. |
| Workspace > **Remote hosts > Import from ~/.ssh/config** | Adds the hosts of your OpenSSH config. |
| Workspace > **Remote hosts > Import from the inventory** | Adds a host per inventory system or server with an address. |

Every entry is also in the [command palette](command-palette.md): type `hosts`.

## Hosts

**New host** asks for:

| Field | |
| --- | --- |
| Name | How the pane lists it; unique in the workspace. |
| Folder | Where it goes (folders nest). |
| Address, SSH port | Host name or IP; the port defaults to 22. Both may hold `{{variables}}` of the active environment. |
| User | The SSH user; empty is your local user name. |
| Sign in with | **Password**, **Private key file** (`~/` for your home folder, with its passphrase if it is encrypted), **My SSH agent and default keys** (`~/.ssh/id_ed25519`, `id_ecdsa`, `id_rsa` and the keys in your [SSH agent](#ssh-agent), then a password prompt if the server offers one) or **The server asks** (keyboard-interactive; one-time codes are asked in a dialog). |
| Password, key passphrase | Stored in `.postfree/`, protected by the OS keyring. Never in the workspace files. Left empty, they are asked when connecting (once per session); tick **Remember it on this computer** in the passphrase prompt to store it. |
| Jump hosts | Other hosts to go through, first one first (OpenSSH's `ProxyJump`). The first hop uses its own jump hosts too. |
| Labels | Comma-separated; each gets a colour. The box completes the labels other hosts use, so one label keeps one spelling. |
| Environment | Free text; `prod`, `staging` and `dev` are suggested and coloured red, amber and green. |
| Operating system | A hint for icons and for the features that open sessions. |
| Inventory item | Links the host to an item of the [infrastructure inventory](infrastructure.md). |
| Description | Notes; also searched. |
| Protocols | **SSH**, and **Enable remote desktop (RDP)** with its port, user, domain, password and display options (see [Remote desktop](remote-desktop.md#from-a-saved-host)). Turn SSH off for a machine you reach only by remote desktop (a Windows box without SSH): the SSH fields hide and aren't required. |
| Tunnels | Saved port forwards (see below). |

**Test connection** connects once and shows the server's version, or why it failed (for a host with remote desktop only, whether its RDP port answers). It stays at the bottom of the dialog with its result and any error, whichever sections are open. **Duplicate** (`Ctrl+D`) opens a copy in the dialog, secrets included.

![The host dialog with name, address, sign-in, labels, environment and a saved tunnel](../images/user-guide/remote-hosts-new.png)

## The pane

- **Favourites** and **Recent** (the last five hosts you connected to, tunnelled through or opened) come first, then your folders. Both are kept on this computer only, and so is which folders are collapsed. The toolbar's last button collapses or expands them all.
- Each host's row shows its name, environment and state over its address and labels.
- **Search** is fuzzy over name, address, user, labels, environment and folder (`wfr` finds `web-frontend`), and finds text in the description. With several words all must match: `prod web`.
- The **chips** under the search filter by environment and label; several chips of one kind show hosts with any of them. Right-click a label chip to pick its colour (saved in `hosts/labels.json`, so teammates see it too).
- The **dot** on each row is the last TCP check of the host's SSH port (or remote desktop port): green answers, red doesn't, grey not checked, behind a jump host, or an address whose variable the active environment doesn't set. The pane checks when it is shown and when a host is added or its address changes (results are reused for two minutes); the refresh button checks again now.
- The **status line** counts the hosts and how many answered. **Down** shows only the ones that didn't. While a filter is on it says how many match, and **Clear** removes the search and every filter.
- The **card under the list** says what is selected. For a host: its address, jump hosts, folder and description, with a button for each thing you can do on it. For a folder or several rows: how many hosts, with **Terminals**, **Run…** and **Organize**, and for a folder what new hosts in it start with.
- **Ctrl+click** and **Shift+click** select several rows, and they stay selected after a change, so you can make the next one straight away. **Organize** (on the card, or in the right-click menu) applies to all of them, a selected folder's hosts included: **Add labels…**, **Remove label**, **Environment**, **Move to** (with **New folder…**) and **Sign-in and jump host…**, which sets the user, sign-in, key file, password and jump host of many hosts at once and changes only what you fill in. Right-click also has **Run playbook on these hosts…**: an [Ansible run](ansible.md#running-a-playbook) on the saved hosts, limited to the selection.
- **Drag** hosts or folders onto a folder to move them there; onto a host, or the top edge of a folder, to place them in front of it; onto empty space for the top level; onto **Favourites** to add them to favourites. A line or an outline shows where they will land. Right-click a folder (or empty space, for the top level) for **Sort by name**. Only the files whose position changed are rewritten, so a move stays small in the workspace's git history.
- Right-click a host for what you can do on it, then **Edit…**, **Duplicate**, **Test connection**, favourites, **Run a command…**, **Organize**, **Copy** (the address, or the equivalent `ssh -J … -p … user@host`), **Rename…** (`F2`), **Forget host key** and **Delete…** (`Delete`). Deleting a host others jump through names them first. Features that open a session on a host (a terminal, a file browser, **Remote desktop**) add their entries at the top of this menu, and double-click or `Enter` runs the first of them; without one, double-click opens the editor. A Windows host without remote desktop offers **Enable remote desktop…**. **Open terminal**, **Files (SFTP)**, command snippets and **Run a command…** on many hosts are described in [SSH terminal, files and commands](ssh-sessions.md).

## The hosts table

For managing many hosts, the **hosts table** shows them all in a tab, one tab per workspace; opening it again goes back to it.

- **Columns**: status (the reachability dot), name, address, port, user, sign-in, environment, labels, folder, OS, protocols, jump hosts and last used. Click a header to sort by it (`web2` comes before `web10`, and `10.0.0.9` before `10.0.0.10`), and drag a header's edge to resize it or the header itself to move it. The columns button chooses which ones show, and is remembered on this computer. Sorted by name to start with; sort, widths and column order last until the tab is closed.
- **Search, chips and Down** are the pane's, not a second set: what you filter in the table filters the pane, and the other way round, so both always show the same hosts. The table keeps its sort column while you search, where the pane puts the best matches first.
- **Select** with `Ctrl+click`, `Shift+click`, `Shift` and the arrow keys, and `Ctrl+A`. The buttons above the table act on the rows selected here, whatever is selected in the pane: **Terminals**, **Run…**, **Run playbook…**, **Organize** (labels, environment, **Move to**, sign-in and jump host) and **Delete…**. A row a filter hides stops being selected.
- **Double-click**, `Enter`, `F2`, `Delete`, `Ctrl+D` and the right-click menu do what they do in the pane.
- The table stays live: reachability results, edits, pulls and teammates' changes show up in it, and the selection stays. While a check runs the rows don't reorder under you; click the Status header again to sort on the new results.

![The Remote hosts pane beside the hosts table, with environment and label chips and a status dot per host](../images/user-guide/remote-hosts.png)

## Folder defaults

Right-click a folder for **Folder defaults…**: the user, SSH port, sign-in, key file, jump hosts, environment and labels a new host in it starts with. They show on the card when the folder is selected.

- A new host in the folder starts with them filled in, in the host dialog, where you can change them. Each field comes from the nearest folder that sets it, then its parents. Picking another folder in the dialog fills in that folder's, leaving what you typed.
- They are **copied once**, not inherited: a host file always holds its real settings, and changing a folder's defaults or moving a host changes nothing about the host.
- **Apply to the hosts in this folder…** (right-click, once it has defaults) sets them on the hosts already there, including those in its subfolders, after saying how many change and what. Only the fields the folder sets are applied. Labels are added to the ones a host has. A host without SSH takes only the environment and labels. A field a subfolder sets itself stays that subfolder's on its hosts. A jump host named by the defaults keeps its own route, so nothing ends up jumping through itself.
- Defaults are shared with the workspace in `group.json`, so they hold no passwords or passphrases: those stay on each computer.
- Deleting a host a folder's defaults name as a jump host says so. New hosts there then start without it, and the card shows "a missing host" until the defaults are saved again.
- Imports don't use them.

## Host keys

The first time PostFree connects to a host it shows the key's SHA256 fingerprint and asks whether to trust it (trust on first use). Trusted keys are kept in `.postfree/known_hosts`, in OpenSSH's format. A host already in your `~/.ssh/known_hosts` (plain or hashed names) is trusted without asking, and one whose key differs from that file's is warned about as changed; PostFree only reads that file. If a host later presents a different key of the same type, the connection stops with a warning: it may be intercepted, or the server was reinstalled. Trust the new key only if you know why it changed. **Forget host key** removes a host's keys, so the next connection asks again.

## Tunnels

Each host can keep port forwards:

| Kind | Listens | Forwards to |
| --- | --- | --- |
| Local (`-L`) | Here, on the listen address and port (127.0.0.1 by default). | The target host and port, as seen from the server. |
| Remote (`-R`) | On the server, on the listen address and port. | The target host and port, as seen from this computer. |
| Dynamic (`-D`) | Here: a SOCKS proxy. | Wherever each client asks, through the server. |

Start or stop them from the host's right-click menu (**Tunnels**). A remote desktop session to a host behind jump hosts adds its own tunnel here while it runs. Running tunnels are listed at the bottom of the pane with where they listen; a tunnel that can't start stays there with the reason until you dismiss it. When the connection of a running one drops, PostFree reconnects it, waiting from 1 up to 30 seconds between tries, until it is back or you stop it; a refused sign-in or a changed host key ends it. If only one connection through a tunnel fails (nothing listens at its target, say), the tunnel goes on and shows why. Tunnels end when the workspace closes or the app exits.

## Server management and logs

For Linux hosts, **Manage server** in the host's menu opens a tab with an overview (health, live CPU, memory, network and disk charts), systemd services, processes, listening ports and Docker, and **Logs** opens a log view of the journal, log files and containers, of one host or several merged by time. See [Server management and logs](server-management.md).

## Connections

All features share one SSH connection per host: a tunnel, a terminal and a file browser on the same host use the same login. A connection stays open while something uses it and for five minutes after, sends a keepalive every 30 seconds, and gives up connecting after 15 seconds. Connections through jump hosts reuse the jump host's connection.

## Import

- **~/.ssh/config**: every concrete `Host` alias (no wildcards) with what applies to it, as ssh reads it: `HostName` (with `%h`), `User`, `Port`, `IdentityFile` and `ProxyJump` from every matching block, the first value winning, so `Host *` defaults apply. A `ProxyJump` names another alias or is `user@host:port`, which becomes a host of its own. Aliases that are already hosts are skipped. `Include` and `Match` blocks are not read.
- **Inventory**: a host for each system (OS host, hypervisor, VM, container) with an IP, and each server, NAS, desktop, laptop or network device with a NIC address, linked to its item, with its tags as labels and notes as description. Windows systems get remote desktop instead of SSH. Items already linked to a host are skipped.

Imported hosts go into an **SSH config** or **Inventory** folder.

## Files

```text
hosts/
  labels.json                  label colours
  Production/
    group.json                 a folder and its defaults for new hosts
    web1.host.json             a host
  bastion.host.json
  snippets/
    Disk usage.snippet.json    a command snippet
    db/
      Vacuum.snippet.json      a snippet in the db folder (plain folders, no group.json)
```

A host file holds no secrets (SSH and remote desktop passwords, key passphrases); a teammate who pulls it enters their own. A host made by a sync has a `source` field saying what made it (`pve:<connection id>:<vmid>` for a [Proxmox VE](proxmox.md#guests-as-hosts) guest), so the next sync updates it; hosts without one are never touched by a sync.

## SSH agent

PostFree signs in with the keys of a running SSH agent: the one `SSH_AUTH_SOCK` points to on Linux and macOS, the **OpenSSH Authentication Agent** service and Pageant on Windows. The keys never leave the agent.

- **My SSH agent and default keys** tries the key files in `~/.ssh` first, then the agent's other keys. Servers give up after a few refused keys, so with many in the agent only the first ones are tried.
- An encrypted key file, chosen or default, whose key is in the agent doesn't ask for its passphrase. PostFree recognizes it by the `.pub` file beside it.

## Ansible

The saved hosts are an Ansible inventory too: pick **Saved hosts (Remote hosts)** as the inventory of a run, or **Import hosts > Remote hosts** in an inventory editor. Any saved SSH host with Ansible installed can be the control host a playbook runs on. See [Ansible](ansible.md#the-saved-hosts-as-an-inventory).

## Limits

- Agent forwarding (`ssh -A`) and certificates held by an SSH agent are not supported.
- `@cert-authority` and `@revoked` lines and wildcard patterns in `~/.ssh/known_hosts` are skipped.
