# Proxmox VE

PostFree manages Proxmox VE clusters and single nodes through their API (port 8006): every node, virtual machine, container and template with its live status, power actions, consoles, snapshots, backups, metrics, clone, create, migrate and delete, and the guests as hosts in [Remote hosts](remote-hosts.md).

A connection can also be a **Proxmox Backup Server** (port 8007): its datastores, snapshots, garbage collection, verify, prune and jobs (see [Backup Server](#backup-server)).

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
| Server | **Proxmox VE** (a cluster or node) or **Proxmox Backup Server**. |
| Name | How the pane calls it. |
| API URL | `https://pve.lan:8006` (port 8006 when none is given; a Backup Server's 8007). May hold `{{variables}}` of the active environment. |
| User | The user with its realm: `root@pam`, `ops@pve`. |
| Sign in with | **Password** (a ticket; a second factor, TOTP or a recovery key, is asked when the account has one) or **API token**. |
| Token id | For an API token: the part after `!` (Datacenter > Permissions > API Tokens). |
| Password or token secret | Kept on this computer only, protected by the OS keyring, never in the workspace files. Empty: asked when the pane connects, with a choice to remember it. |
| Trusted certificate (SHA-256) | Filled in when you trust the server's certificate. |
| Hosts folder for synced guests | Where **Add to Hosts** and **Sync all guests** put the guests' hosts. Unset: a folder named after the connection, made the first time. |
| SSH host of node … | One per node, once the connection has connected: the saved host to reach that node over SSH, for **Shell over SSH** and **Serial over SSH**. |

**Test connection** signs in and lists the nodes (a Backup Server's datastores). Proxmox's own certificate is self-signed: the first connection shows its SHA-256 fingerprint and asks whether to trust it. Compare it with the node's **System > Certificates** page (or `pvenode cert info`) first. The trusted fingerprint is saved in the connection (it is not secret); a different certificate later asks again, as a changed one.

For least privilege, use an API token with the roles the actions need (`PVEVMUser` for power and consoles, `PVEVMAdmin` for settings, snapshots and backups, `PVEDatastoreUser` on backup storages).

## The pane

Each connection opens to its nodes, and each node to **Virtual machines**, **Containers** and **Templates** (closed until you open it). A row shows the guest's status (the dot), CPU and memory in use, and its tags; the tooltip has the uptime, the lock and the HA state.

| Action | Does |
| --- | --- |
| Double-click, `Enter` | A running VM: its graphical console. A running container: its console. Anything stopped, a template or a node: its details. A connection, group or category: opens or closes it. |
| `Ctrl+Enter` | The guest's or node's details; on a connection, its Datacenter tab. |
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
| **Deploy from template…** (a VM template) | A new VM from the template in one step: id, name, target node, linked or full clone, cores, memory, the boot disk's size, and cloud-init (user, password, SSH keys, each NIC's address, DNS, upgrade on first boot); then it starts. Only what differs from the template is changed. |
| **New template from cloud image…** (on a node) | Pick Debian, Ubuntu, Rocky Linux, AlmaLinux or any qcow2, raw or vmdk URL. Proxmox downloads it to a storage with the **Import** content type (once; Proxmox VE 8.4 or later), imports it as the boot disk, adds a cloud-init drive, a serial console and the guest agent, grows the disk and makes it a template. |
| **New virtual machine…** (on a node) | The [New VM builder](#new-vm-builder), step by step. |
| **New container…** (on a node) | The [New container builder](#new-container-builder), step by step. |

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

**Details** opens a tab per guest or node; **Datacenter** (on a connection, or `Ctrl+Enter`) opens the cluster's tab. Only the section on screen is read, and only while the tab shows; `F5` reads it again.

A guest's tab:

| Section | Shows |
| --- | --- |
| Summary | Status and uptime, node, kind, OS type, addresses, CPU, memory, disk, tags, start at boot, HA and lock, the description. **Edit settings…** changes the name, cores, memory, tags, description and start at boot (refused if someone changed the configuration since it was read). **Resize disk…** grows a disk by (`+10G`) or to (`64G`) a size. |
| Hardware | Memory, processors, BIOS, display, machine, SCSI controller, disks, CD/DVD drives, network devices, USB and PCI devices, serial ports, EFI disk, TPM, unused disks, boot order and the guest agent (a container's memory and swap, cores, root disk, mount points, network devices and features). A change a running guest can't take at once shows as **pending** under its row until the next start. **Add** puts in a disk (with its format: raw, qcow2, vmdk), mount point, CD/DVD drive, network device, USB or PCI device (one of the node's, or a resource mapping, with which the VM can move between nodes), serial port, EFI disk or TPM; **Edit…** opens the row's form (memory and ballooning, sockets, cores and CPU type, cache and discard, bridge, VLAN and firewall, the disc in a drive, boot order, container features…); **Edit value…** edits any row as its raw config value; **Remove…** detaches a disk (it stays as an unused disk) or deletes an unused one, and takes other devices off; **Resize…** and **Move disk…** (to another storage, live for a running VM) act on the selected disk. |
| Metrics | CPU, memory, network and disk IO charts over the last hour, day or week (hover for values). |
| Snapshots | The snapshots as a tree, oldest first, with "Now" under the one it is based on. Take, roll back (asks first), delete and describe. |
| Backups | The guest's backups on the node's backup storages. **Back up now…** (storage, mode, compression, notes), **Restore…** (as a new guest, or over this one after a confirmation) and **Delete…**. |
| Cloud-Init | VMs and VM templates: the cloud-init drive, user, whether a password is set, SSH keys, each NIC's address, DNS and upgrade on first boot. **Edit…** changes them (SSH keys start from `~/.ssh/*.pub` when it has none; the password is sent to Proxmox once and kept nowhere). **Regenerate image** writes the drive now (Proxmox also does it at the next start), **Preview…** shows the user-data and network config the guest will read, and **Add cloud-init drive…** / **Remove drive…** manage the drive. |
| Agent | VMs, through the QEMU guest agent: whether it runs, the OS, kernel, host name, signed-in users, mounted file systems and whether they are frozen. **Run a command…** (with `/bin/sh -c`, PowerShell, `cmd /c`, or as typed; with optional input) shows its output and exit code; **Stop waiting** gives up on a long one (it goes on in the guest). **Read a file…**, **Write a file…** (up to 60 KiB), **Set a password…** for an account inside the guest, **Freeze file systems…**, **Thaw** and **Trim**. **Turn on the agent…** when it is off in the config. |
| Firewall | The firewall panel (below), for this guest: its rules, options, aliases, IP sets and log. |
| Tasks | The guest's recent tasks; select one for its log, which grows while the task runs. |

A node's tab:

| Section | Shows |
| --- | --- |
| Summary | Usage and charts (CPU, memory, network, load and IO wait), DNS and time zone. **DNS…** sets the search domain and servers, **Time zone…** the node's zone; **Reboot…** and **Shut down…** ask first. |
| Storage | The node's storages with their usage; select one for its content (filter by ISO, template, backup, disk…). **Upload…** sends an ISO, container template or disk image from this computer (with its progress and an optional SHA-256; **Cancel upload** stops it), **Download from URL…** has Proxmox fetch one itself, **Container templates…** downloads from Proxmox's catalogue, **Notes, protection…** edits a backup, **Delete…** removes a volume. |
| Disks | The physical disks: model, size, what uses them, SMART health and wearout. **SMART…** shows the attributes, **Initialize with GPT** and **Wipe…** (type the disk to confirm) prepare a disk, and **New ZFS pool…** (RAID level, disks, compression, ashift), **New LVM-thin…**, **New LVM…** and **New directory…** (ext4 or xfs) build on free disks, as a storage too. |
| Network | Bridges, bonds, VLANs and NICs with their addresses. **Add** a bridge, bond or VLAN, **Edit…** (addresses, gateway, ports or slaves, bond mode, VLAN aware, MTU, autostart, comment) and **Remove…**: changes wait as pending (their diff shows under the list) until **Apply changes…**, or **Revert…** drops them. |
| Updates | The packages waiting for an upgrade (from the node's last index refresh). **Refresh index** runs `apt update`, **Upgrade…** runs Proxmox's upgrade in the built-in terminal. Below, the APT repositories: **Enable / disable** a line, **Add…** a Proxmox repository (No-Subscription, Enterprise, test). |
| Services | The node's services and their state: **Start**, **Stop…**, **Restart…**, **Reload**. |
| System log | The last 200 to 5000 lines of the journal; type to filter. |
| Certificates | The certificates the node serves and when they expire. **Upload custom…** (PEM chain and key; the API restarts with it), **Remove custom…**, **ACME domains…** (account and up to 5 names, each with an optional DNS plugin), **Order certificate** and **Renew**. |
| Firewall | The firewall panel (below), for this node: its rules, options and log. |
| Ceph | Ceph through this node. **Status**: health and its checks, space, OSDs, placement groups, and the cluster's flags (**Set / clear**, such as noout for maintenance); with no Ceph yet, **Install Ceph…** (Proxmox's installer in the built-in terminal) and **Set up…** (its networks). **OSDs**: **Create OSD…** on a free disk (with a DB or WAL disk, a device class, encryption), **In / out**, **Scrub**, **Deep scrub**, **Destroy…** (once out and down, the name typed to confirm). **Pools**: **Create pool…** (size, min. size, autoscale, application, an RBD storage of it), **Edit…**, **Destroy…**. **Monitors and managers**: add a monitor, manager or metadata server on this node, destroy one. **CephFS**: create one with its storage. |
| Tasks | The node's tasks and their logs. |

**Shell** opens the node's shell.

The Datacenter tab:

| Section | Shows |
| --- | --- |
| Storage | The cluster's storages (type, content, where, nodes, retention, disabled). **Add…** asks for the type (Directory, NFS, SMB/CIFS, Proxmox Backup Server, LVM, LVM-thin, ZFS, iSCSI, BTRFS, Ceph RBD, CephFS) and then its fields (Ceph: blank for the cluster's own Ceph, or an external cluster's monitors, user and key); **Test** asks the first node what it finds (NFS exports, SMB shares, volume groups, thin pools, ZFS pools, iSCSI targets). **Edit…** changes the content, nodes, retention (`keep-last=3,keep-weekly=4`), options and passwords; **Enable / disable** and **Remove…** (the data stays). |
| Backup jobs | The cluster's scheduled backups: schedule, which guests (all, these, all but these, a pool's), storage, mode, compression, retention, next run; and the guests no job covers. **Add…** and **Edit…** (schedule as a calendar event such as `21:00`, `sat 02:00` or `mon..fri 22:30`, a node, notes, email), **Run now…** (a backup on each node the job covers), **Enable / disable** and **Remove…** (its backups stay). |
| Users | The users (realm, name, email, groups, expiry, disabled) and, below, the selected user's API tokens. **Add…** (pve realm with a password, or a pam or other realm's user), **Edit…**, **Password…**, **Enable / disable**, **Remove…**; **Add token…** (with or without privilege separation, an expiry) copies the new token's secret to the clipboard, the only time Proxmox shows it. **Second factors…** lists a user's (TOTP, WebAuthn, recovery keys), removes one, or unlocks a user locked out after wrong codes. |
| Groups | Groups and their members; add, comment, remove. Members are set in each user's **Edit…**. |
| Roles | Proxmox's roles and your own with their privileges; **Add…** and **Edit…** a custom role from Proxmox's privileges (one per line). |
| Permissions | Who has which role where: **Add…** gives a role on a path (`/`, `/vms/100`, `/storage/local`, `/pool/web`, `/nodes/pve`) to a user, group or API token, optionally for what is under it; **Remove…** takes it back. |
| Pools | Resource pools with their guests: add, comment, **Add members…** and **Take out…** (guest ids, storages), remove an empty one. |
| Firewall | The firewall panel (below), for this datacenter: rules for every node, options, aliases, IP sets and security groups. |
| HA | The HA manager's status (quorum, manager, each node) and the guests under HA with the state HA reports. **Add…** puts a guest under HA (state, group, restart and relocate tries), **Edit…**, **Move…** (migrate live, or relocate), **Remove…**. Below, the HA rules (Proxmox 9: node affinity, with nodes, priorities and strict; resource affinity, keeping guests together or apart; a guest's **Failback**), or on older versions the HA groups (nodes with priorities, restricted, no failback). |
| Replication | The storage replication jobs (guest → target node, schedule, rate limit) with their last run, its duration or error, and the next. **Add…** (the guest's disks copied to another node on a schedule; ZFS on both), **Edit…**, **Run now**, **Enable / disable**, **Remove…**. |
| Realms | The sign-in realms: **Add…** an LDAP, Active Directory or OpenID Connect realm (servers, mode, base DN, bind user; issuer, client ID and secret), **Edit…**, **Sync…** an LDAP or AD directory's users and groups (dry run, remove what is gone), **Remove…**. |
| ACME | The ACME accounts (**Register account…** with Let's Encrypt or another CA, accepting its terms, with external account binding when it asks; change the email; deactivate) and the DNS challenge plugins (**Add…** with the DNS provider's API and its settings, a validation delay). Nodes pick an account and domains in their Certificates section. |
| Resource mappings | Proxmox 8: names for a USB or PCI device on each node (**USB mapping…**, **PCI mapping…** with the device picked on each node). A guest using a mapping can move between those nodes. |
| SDN | Software-defined networking: **Zones** (simple, VLAN, QinQ, VXLAN, EVPN), **VNets** (in a zone, with a tag, VLAN aware, isolated ports) and the selected VNet's subnets (gateway, SNAT, DHCP range), and **Controllers** (EVPN, BGP, IS-IS). Changes are marked as new, changed or removed until **Apply…** writes them on every node; **Revert…** drops them. Guests attach to a VNet as to a bridge. |
| Tasks | Every node's recent tasks and their logs. |

![A virtual machine's Summary: status, node, addresses, CPU, memory and disk](../images/user-guide/proxmox-guest.png)

### The firewall panel

The same panel serves the datacenter, a node and a guest. Its header shows whether that firewall is on; **Options…** edits it.

| Section | Shows |
| --- | --- |
| Rules | The rules, tried from the top: direction (in, out, forward for routed traffic on the datacenter and nodes from Proxmox 8.3 with the nftables firewall, group), action, what they match (macro or protocol, source, destination, ports, interface, logging) and comment. **Add…** (a new rule goes first; a rule of direction group applies a security group), **Edit…**, **Enable / disable**, move up or down, **Remove…**. Source and destination take an address, network, range, an alias or an IP set (`+name`); the form lists those it can use. |
| Options | On or off, the incoming and outgoing policy, and the level's filters and logging (a guest: DHCP, MAC and IP filter, NDP, router advertisements). Turning the datacenter's firewall on asks first: every node then drops what no rule lets in. |
| Aliases | Names for addresses and networks (datacenter and guests). |
| IP sets | Lists of addresses, with excluded entries (datacenter and guests). |
| Security groups | Rule sets to apply in many places, each with its own rules (datacenter). |
| Log | The firewall log's last 500 lines (nodes and guests). |

A guest's rules apply to its network devices that have **Firewall** ticked (Hardware), and only while the datacenter's firewall is on.

## Cloud-init builder

**Cloud-init profiles** (right-click a connection or the pane's empty space) opens or creates a profile in the builder tab: what a VM sets up on its first boot, as plain fields, with the cloud-config they make beside them as you type.

| Card | Sets |
| --- | --- |
| System | Time zone and locale. The host name is the VM's name. |
| User and SSH | A user to create (or none: the image's default user gets the keys), sudo without a password, shell, extra groups, SSH public keys (**Add my keys** adds this computer's `~/.ssh/*.pub`), password sign-in and root sign-in over SSH. |
| Packages | The QEMU guest agent (installed and started), update and upgrade, packages to install. |
| Files | Files to write: path, permissions, owner and content. |
| Commands | Commands run once as root at the end of the first boot, and a reboot when done. |
| More cloud-config | Any other cloud-config keys as YAML, merged over the rest; a mistake shows above the preview. |

`Ctrl+S` saves the profile as a workspace file, shared through git; **Copy** copies the cloud-config. A profile never holds a password: sign in with the keys, or set one in the VM's Cloud-Init section.

**Apply to VM…** (in the builder, or **Apply profile…** in a VM's Cloud-Init section) writes the cloud-config as a snippet (`postfree-<profile>.yaml`) to a storage of the VM's node that holds snippets, and makes it the VM's user-data (`cicustom`). It adds a cloud-init drive when the VM has none. Proxmox's API can't write snippet files, so this goes over the node's SSH host (set in the connection; its user needs root). The VM's own cloud-init user, password and keys then don't apply; its network settings still do. **Detach profile…** goes back to them; the snippet file stays.

## New VM builder

**New virtual machine…** opens a builder with its steps on the left; **Next** checks a step before the next one (a step done can be gone back to from the list), and **Create** on the last step creates the VM.

| Step | Sets |
| --- | --- |
| General | The node (its storages, ISO images and bridges are read when you pick it), the VM id (the next free one), name, resource pool, tags, start at boot. |
| OS | An ISO image picked from all the node's ISO storages (with their size), with a search; **Upload…** sends one from this computer and **From URL…** has the node download one, then picks it. Or no media. The OS type, guessed from the ISO's name; for Windows, a drivers ISO (virtio-win) in a second CD drive. |
| System | BIOS (SeaBIOS or UEFI with an EFI disk and Secure Boot keys), machine (i440fx or q35), SCSI controller, a TPM 2.0, the QEMU guest agent. A Windows OS type sets UEFI, q35 and a TPM unless you changed them. |
| Disks | Any number of disks: bus, storage (with its free space), size, format, cache, discard, SSD, IO thread, backup. |
| CPU | Sockets, cores (the vCPU total shown), CPU type, NUMA. |
| Memory | Memory with size buttons (1 to 32 GiB), ballooning and its minimum. |
| Network | A bridge or SDN VNet picked from the node's (with its address), model, VLAN tag, MAC, firewall; or no network. |
| Confirm | What the VM will be, and the configuration Proxmox gets; start it after creating. |

## New container builder

**New container…** opens the same kind of builder for a container (LXC).

| Step | Sets |
| --- | --- |
| General | The node, the container id (the next free one), hostname, root password (sent to Proxmox once and kept nowhere) and SSH public keys for root (**Add my keys** adds this computer's `~/.ssh/*.pub`); one of them is needed. Unprivileged (the safe choice), nesting (systemd and containers inside), keyctl and FUSE; resource pool, tags, start at boot. |
| Template | A template picked from all the node's template storages (with their size), with a search; **Catalogue…** has the node download one from Proxmox's catalogue and **Upload…** sends one from this computer, then picks it. |
| Disks | The root disk's storage (with its free space) and size; any number of mount points, each a new volume (storage, size, backed up) or a node directory (a bind mount, which needs `root@pam`), read-only if you like. |
| CPU | Cores (blank: all of the node's) and a CPU limit in cores' worth of time. |
| Memory | Memory with size buttons (256 MiB to 8 GiB) and swap. |
| Network | A bridge or SDN VNet picked from the node's; IPv4 by DHCP, static (address with prefix and a gateway) or none; IPv6 none, DHCP, SLAAC or static; the device's name, VLAN tag, MAC, firewall. Or no network. |
| DNS | Search domain and DNS servers; blank keeps the node's. |
| Confirm | What the container will be, and the configuration Proxmox gets (without the password and keys); start it after creating. |

## Network map

**Network map** (right-click a connection or a node, or the button at the top of the Datacenter and node tabs) draws the cluster's network: a lane per node, and in it, left to right, its network ports, bonds, VLANs, bridges and SDN VNets, and its guests, each linked to the bridge or VNet its network devices use (the link's label is the device and its VLAN tag). A VLAN on a bridge and a VNet on its zone's bridge hang off that bridge. Stopped guests and links that are down are grey and dashed; an orange dot marks changes that wait to be applied (a node's network, an SDN VNet). The status follows the pane's poll; `F5` reads the network again.

| To | Do |
| --- | --- |
| Pan, zoom | Drag the background or use the wheel; `Ctrl`+wheel, `Ctrl+=` / `Ctrl+-`, or the toolbar's buttons; `Ctrl+0` fits the map in view. |
| Rearrange | Drag an item; the chevron of a node folds its lane. **Reset layout** puts everything back. |
| Find | Type a guest, bridge, address, MAC or VLAN tag: the rest dims. **Stopped guests** and **Templates** show or hide those. |
| Act | Select an item for its details (what it is connected to) and its actions beside the map, or right-click it (`Shift+F10`): a guest's power, consoles, firewall and details, **Edit network device…** and **Add network device…**; a node's **Add bridge… / bond… / VLAN…** and **Apply** or **Revert network changes…**; an interface's **Edit…** and **Remove…**; a VNet's **Edit…**, **Remove…** and **Apply SDN…**. The forms are the node's, guest's and Datacenter tab's; the map reads again after each. |
| Keyboard | Arrows move the selection (up and down in a column, left and right along links), `Enter` opens it (a guest's or node's details, an interface's or VNet's form), `Delete` removes an interface or VNet, `Escape` clears the selection. |
| Keep it | **Save image** writes the map as a PNG. |

![The network map of a one-node cluster: bridges linked to guests, with the selected node's actions on the right](../images/user-guide/proxmox-network.png)

## Backup Server

A Proxmox Backup Server connection's row shows how many datastores it has (its tooltip: their use). **Backup server** (right-click it, or `Ctrl+Enter`) opens its tab:

| Section | Shows |
| --- | --- |
| Summary | The version, each datastore's use, and the server's CPU, memory, network and load charts. |
| Datastores | The datastores with their use, comment, maintenance mode and estimated full date. **Add…** (a directory of the server, its garbage collection schedule), **Garbage collection**, **Verify…** (all, the unverified, or the selected snapshot), **Prune…** (a retention, with a dry run), **Add to Proxmox VE…** (as a backup storage of a Proxmox VE connection of the workspace, signing in with this connection's user and secret and trusting its certificate), **Remove…**. Beside it, the selected datastore's snapshots by namespace (size, verification, protection, notes): **Protect / unprotect**, **Notes…**, **Delete…**. |
| Jobs | Sync, verify and prune jobs with their last and next run: **Add verify job…**, **Add prune job…**, **Run now**, **Remove…**. |
| Tasks | The server's tasks and their logs. |

## Proxmox versions

The app reads each server's version once per connection and offers what that version has:

| Feature | Version |
| --- | --- |
| HA rules and a guest's failback (instead of HA groups) | 9.0 |
| Forward firewall rules and the datacenter's forward policy | 8.3 |
| A node's nftables firewall option | 8.2 |
| Pool changes through `/pools` (before: `/pools/<pool>`, used automatically) | 8.1 |
| Resource mappings | 8.0 |

When the version can't be read, the newest is assumed, and the HA section falls back to groups when the server has no HA rules.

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
- **New template from cloud image** takes an `.img` image as qcow2 (as the Ubuntu images are); a raw `.img` fails to import, so give its URL a `.raw` name or convert it first.
- A teammate's change to a profile that is open in the builder shows once you reopen it.
- The network map keeps moved items and folded nodes while its tab is open.
- A Backup Server's sync jobs and remotes are made in its own interface; here they are listed, run and removed.
- Ceph's packages install through Proxmox's own installer in the built-in terminal (it asks for the version and repository).
- Second factors are added by each user in Proxmox's own interface (their name > TFA); here they can be listed, removed and unlocked.
- Most cloud images apply cloud-init on their first boot only: change the settings before the first start, or clean cloud-init inside the guest.
