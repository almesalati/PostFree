# Proxmox VE

PostFree manages Proxmox VE clusters and single nodes through their API (port 8006): every node, virtual machine, container and template with its live status, power actions, consoles, snapshots, backups, metrics, clone, create, migrate and delete, and the guests as hosts in [Remote hosts](remote-hosts.md).

Connections are workspace files, so they are versioned and synced with git and shared with teammates like requests. Passwords and API token secrets are not: they stay on your computer.

## Opening it

| From | Opens |
| --- | --- |
| The **Proxmox VE** tab of the sidebar (View > **Panels > Proxmox VE**, `Ctrl+Alt+P`) | The pane: connections in their groups, each with its nodes and guests. |
| Workspace > **Proxmox VE > New connection…** | The connection form. |
| Quick open (`Ctrl+P`) | Connections (shows the pane) and guests (their console, see [Double-click](#the-pane)). |

Every entry is also in the [command palette](command-palette.md): type `proxmox`.

## Adding a connection

**New connection** (the **+** button of the pane) asks for:

| Field | Meaning |
| --- | --- |
| Name | How the pane calls it. |
| API URL | `https://pve.lan:8006` (port 8006 when none is given). May hold `{{variables}}` of the active environment. |
| User | The user with its realm: `root@pam`, `ops@pve`. |
| Sign in with | **Password** (a ticket; a second factor, TOTP or a recovery key, is asked when the account has one) or **API token**. |
| Token id | For an API token: the part after `!` (Datacenter > Permissions > API Tokens). |
| Password or token secret | Kept on this computer only, protected by the OS keyring, never in the workspace files. Empty: asked when the pane connects, with a choice to remember it. |
| Trusted certificate (SHA-256) | Filled in when you trust the server's certificate. |
| Hosts folder for synced guests | Where **Add to Hosts** and **Sync all guests** put the guests' hosts. Unset: a folder named after the connection, made the first time. |
| SSH host of node … | One per node, once the connection has connected: the saved host to reach that node over SSH, for **Shell over SSH** and **Serial over SSH**. |

**Test connection** signs in and lists the nodes. Proxmox's own certificate is self-signed: the first connection shows its SHA-256 fingerprint and asks whether to trust it. Compare it with the node's **System > Certificates** page (or `pvenode cert info`) first. The trusted fingerprint is saved in the connection (it is not secret); a different certificate later asks again, as a changed one.

For least privilege, use an API token with the roles the actions need (`PVEVMUser` for power and consoles, `PVEVMAdmin` for settings, snapshots and backups, `PVEDatastoreUser` on backup storages).

## The pane

Each connection opens to its nodes, and each node to **Virtual machines**, **Containers** and **Templates** (closed until you open it). A row shows the guest's status (the dot), CPU and memory in use, and its tags; the tooltip has the uptime, the lock and the HA state.

| Action | Does |
| --- | --- |
| Double-click, `Enter` | A running VM: its graphical console. A running container: its console. Anything stopped, a template or a node: its details. A connection, group or category: opens or closes it. |
| `Ctrl+Enter` | The guest's or node's details. |
| Right / Left | Open or close; Left on a guest goes to its category. |
| `F2` | Edit the connection, rename the group. |
| `Delete` | Delete the connection or group from the workspace (the servers are not touched). |
| `F5` | Connect the connection now. |
| Right-click | The row's actions. With several guests selected (`Ctrl`/`Shift`+click): start, shut down, reboot, stop, snapshot and Add to Hosts for all of them. |
| The filter box | Guests whose name, id, tag or node match, under their connection and node. |

**Live updates.** While the pane is on screen and PostFree has the focus, every open connection is read every 3 seconds (one `/cluster/resources` call per connection). A poll changes only the values that moved; the rows themselves stay, so selection and scrolling do not jump. Close a connection's row to stop polling it. A connection that doesn't answer is retried less and less often (up to a minute); a failed sign-in or an untrusted certificate stops its polls until you **Connect** it.

## Guest actions

| Action | Does |
| --- | --- |
| **Start**, **Shut down**, **Reboot** | The guest's task. Its row shows a progress ring while it runs. |
| **Stop**, **Reset** | Ask first: they pull the plug or press the reset button. |
| **Suspend**, **Resume** | Virtual machines. |
| **Take snapshot…** | Name, description, and for a VM whether to include the RAM. |
| **Clone…** | A new id (the next free one), name, full or linked (linked from templates only), target node and storage. |
| **Convert to template…** | A stopped guest becomes a template (asks first; it can't be undone). |
| **Migrate…** | Shows the precondition check (local disks, local resources, nodes that can't take it), then the target node. A running VM moves live; a running container shuts down, moves and starts again. |
| **Delete…** | Type the guest's name to confirm; **Purge** also removes it from backup jobs, replication and HA and deletes its unreferenced disks. Backups stay. |
| **New virtual machine…**, **New container…** (on a node) | Name, id, cores, memory, storage, disk, ISO or template, bridge, OS type; a container's root password is sent to Proxmox once and kept nowhere, and its address is DHCP or static (`192.168.1.50/24` and a gateway). |

A task that fails shows a notification; click it for the task's log.

## Consoles

| Entry | Opens |
| --- | --- |
| **Console** | The built-in [terminal](terminal.md) over Proxmox's termproxy: a container's console, a VM's serial console (the VM needs a serial port, `serial0`), a node's shell. |
| **Graphical console** | The guest's screen in a [VNC viewer](vnc-viewer.md) tab over the API's websocket. Each connect asks Proxmox for a fresh console ticket, so a reconnect just works. |
| More consoles > **Shell over SSH (pct enter)** / **Serial over SSH (qm terminal)** | Through the node's SSH host (set in the connection), in the SSH terminal: `pct enter` gives a root shell in a container, `qm terminal` a VM's serial console (leave it with `Ctrl+O`). The node's SSH user needs root rights. |
| More consoles > **SSH to the guest** | The guest's address (from the QEMU guest agent for a VM, from Proxmox for a container) as a synced host, in the SSH terminal. A VM needs `qemu-guest-agent` running and **Options > QEMU Guest Agent** on. |
| More consoles > **Remote desktop** | A Windows guest's remote desktop, through its synced host (remote desktop on). |
| More consoles > **Graphical console in the browser** | Proxmox's own noVNC page in the default browser (it signs in there). |

## Details

**Details** opens a tab per guest or node. Only the section on screen is read, and only while the tab shows; `F5` reads it again.

A guest's tab:

| Section | Shows |
| --- | --- |
| Summary | Status and uptime, node, kind, OS type, addresses, CPU, memory, disk, tags, start at boot, HA and lock, the description. **Edit settings…** changes the name, cores, memory, tags, description and start at boot (refused if someone changed the configuration since it was read). **Resize disk…** grows a disk by (`+10G`) or to (`64G`) a size. |
| Metrics | CPU, memory, network and disk IO charts over the last hour, day or week (hover for values). |
| Snapshots | The snapshots as a tree, oldest first, with "Now" under the one it is based on. Take, roll back (asks first), delete and describe. |
| Backups | The guest's backups on the node's backup storages. **Back up now…** (storage, mode, compression, notes), **Restore…** (as a new guest, or over this one after a confirmation) and **Delete…**. |
| Tasks | The guest's recent tasks; select one for its log, which grows while the task runs. |

A node's tab has its summary and charts (CPU, memory, network, load and IO wait), its storages with their usage, its network interfaces, its tasks, and **Shell**.

## Guests as hosts

**Add to Hosts** (a guest, or the selected ones) and **Sync all guests to Hosts** (a connection) create or update one [host](remote-hosts.md) per guest in the connection's hosts folder:

- the name is the guest's, the address its IP when Proxmox sees one (else the name, for DNS);
- labels `pve` and `node:<node>`, the OS from the guest's OS type;
- Windows guests get remote desktop (and no SSH, when the host is new).

A synced host remembers which guest it is (`"source": "pve:<connection id>:<vmid>"` in its file), so a later sync updates it, even after you moved it to another folder or the guest was renamed. Hosts you made yourself are never changed or deleted, and a sync never deletes hosts.

## Files

```text
proxmox/
  Lab/
    group.json                 a group of connections
    homelab.pve.json           a connection
```

The file format is in [Workspace files](../workspace-format/files.md#proxmox-ve). The password or token secret is in `.postfree/state.json`, per machine.

## Limits

- Details tabs don't come back with the session after a restart; open them again from the pane.
- Connections and groups move with **Move to**; dragging them isn't supported.
- The create dialogs list the storages, ISOs, templates and bridges of the node they were opened on.
- Snapshot and backup lists refresh when shown and after an action, not on every poll.
