# Changelog

All notable changes to PostFree are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

Add each user-visible change under **Unreleased**. To release, rename that section to `[x.y.z] - YYYY-MM-DD`, add a new empty **Unreleased** above it, update the links at the bottom, commit, then publish a GitHub Release tagged `vx.y.z`: the Release workflow builds the packages, attaches them, and uses this file's section for that version as the release description.

## [Unreleased]

### Added
- Response history: **Restore request** puts the request that got a past response back in the editor, as unsaved edits. A past response also shows its request in the **Request** tab, with credentials masked. Responses recorded before this version have only the method and URL.
- Workspace home: show the collections as boxes instead of a list, with the button next to **New collection** or in Preferences > General.
- Tabs: **Only this collection's tabs** (Preferences > General, or the Workspace menu) shows only the tabs of the collection picked in the sidebar. The other collections' tabs stay open and come back with their collection.

## [0.9.0] - 2026-12-28

### Added
- SQL editor: a right-click menu with Run, Explain, Format, Comment and Save, and `Ctrl+Shift+/` to comment or uncomment the selected lines.
- SQL results: copy rows as an `INSERT` or an `IN` list, copy column names, filter by a cell's value and sort from the right-click menu. In the table data editor the filter goes into the `WHERE` box.
- SQL client: right-click menus on the history (insert, open in a new tab, copy) and on messages (go to the error, run alone, copy).
- Databases explorer: **New statement** (`SELECT`, `INSERT`, `UPDATE`, `DELETE`, count) for a table, **Use in the current query**, **Insert name into the query**, **Duplicate connection**, and **Copy SQL** of a saved query.
- Tabs: **Save**, **Reopen closed tab** and, for a query, **New query on this connection** on a tab's menu. Closed SQL and script tabs can be reopened too.
- Requests: **Send with environment**, **New request next to it** and copying the name or id from the sidebar menu; **Expand all** and **Collapse all** on a collection or folder.
- Responses: copy, save, open externally or keep as an example from the body's right-click menu, and copy a header's name or value.
- **Variables** tab: globals, environments and collection variables in one searchable list with one editor. Search also finds a set by the name of a variable in it, and **Discard changes** reverts one environment without touching the others.
- Collections: **Variables** in a collection's menu opens its variables.
- MCP server: clients can work with databases (full access). New tools describe a database and its tables, explain a query with its slowest steps, list, read and save saved queries, and read the SQL history. `query_database` can use another database on the server, run a saved query, limit the rows and return CSV.
- MCP server: `execute_sql` changes a database in one transaction. You see the whole SQL and allow each call, whatever the other settings are.
- MCP server: clients can compare two responses, or a request's answers in two environments, check a response against a JSON Schema, generate tests from one, and export collections.
- MCP server: pick your client under **Add to a client** in Preferences and copy the ready command or config entry that adds PostFree to it, with the URL and token filled in.
- MCP server: **New token…** in Preferences replaces the access token, so a client that has the old one is refused.
- MCP server: `call_grpc` and `send_websocket` call gRPC methods and exchange WebSocket messages.
- Insomnia import: Socket.IO requests, path parameters, examples, WebSocket messages of v5 files, and the headers, auth, scripts and descriptions set on a collection or folder.

### Changed
- Collection runner: pick the run's environment in its window, without changing the active one. Failed tests are red with the reason in the **Problem** column, and double-click or `Enter` on a row opens its request.
- Proxmox pane: names no longer disappear in a narrow sidebar. Usage is shorter (CPU and memory in percent; the tooltip has the sizes) and gives way to the name.
- Proxmox details tabs, network maps and Backup Server tabs come back after a restart, like other tabs.
- Body, auth and database engine lists show proper names, such as JSON, OAuth 2.0 and PostgreSQL.
- Plugins: a request hook can ask to run in collection runs and in monitors on this computer as well (`unattended`), so signed requests are signed there too. The install prompt says so, and a hook that fails there is an error of the run. The plugin contract is now 1.2; plugins made for 1.0 and 1.1 keep working.
- Monitors: due monitors on this computer run side by side, up to four at a time, so a slow one no longer delays the rest.
- Remote hosts: **My default keys** also signs in with the keys of your SSH agent (OpenSSH, Pageant), and an encrypted key file that the agent holds no longer asks for its passphrase.
- Remote hosts: a tunnel whose connection drops reconnects by itself until it is back or you stop it. One failed connection through a tunnel no longer ends the tunnel.
- VNC: a connection that dies silently is noticed within about 30 seconds, instead of showing as connected.
- OpenAPI import: a definition split over several files imports whole. Relative references to JSON and YAML files beside it are followed.
- cURL import: a file with several commands gives a request for each, named after the comment above it. PostFree's own cURL export can be imported again.
- Insomnia import: the proto files in an export are written to the workspace's `protos` folder, and its gRPC requests use them instead of server reflection.
- Variables tab: a value you are editing that is changed elsewhere before you save is marked with a warning sign, on the row and in the list. Click it to use the other value, or save to keep yours.
- Import: environments that come with a collection are locked to it, also when a Postman environment file is picked together with one collection. The sidebar selects the imported collection, so its environments show right away.
- Import: the summary is now a report per file: its detected format, what was added, which collection its environments belong to, where secret values are kept, and a note when you already had a collection with that name. Failed files come first.
- Import: a file with nothing to import is refused with the reason, and unsupported Postman auth types are named in a warning.
- Environments: the sidebar's **Environments** section and the **Variables** tab list only what belongs to the selected collection: its own environments and the shared ones. A **Show all** button in both, off by default, lists every collection's.
- The settings folder is now named `PostFree` instead of `PostFree.Avalonia`. PostFree renames it on the first start, so your settings, sign-in and plugins carry over.
- Preferences: the long General page is now five pages: General, Fonts and editor, Requests, Git and MCP server.
- MCP server: a failed send comes with a hint about the likely cause, and with the variables that had no value. `query_database` says when there are more rows than it returned.
- The environments tab is now the **Variables** tab, without the separate overview: each row shows what's active, its number of variables and whether it has unsaved changes, and a save writes only what you edited.
- Environment editor: the initial and current value columns have the same width, and an empty current value shows the initial value it falls back to.
- Environments: a new environment is ready to be named at once.
- Sidebar: the **Environments** section shows how many variables each environment has, the active one's name while collapsed, and why the list is empty.
- MCP server: when PostFree asks you to allow a send, sync or delete, the question is a notification above your other windows, so you see and answer it while PostFree is in the background or minimized.
- MCP server: a client that can ask you itself and PostFree now ask at the same time. The first answer counts and closes the other question, and a notification you closed is back when you return to PostFree.
- SQL client: a new query starts on the connection and database you are working with, or the last ones you picked, instead of the first connection.
- Sidebar: with **Follow the active tab** on, switching tabs also selects the tab's request or folder in the list and scrolls to it. The keyboard focus stays in the tab.
- Infrastructure views and the hosts table come back after a restart, like other tabs.
- Saving current values, secrets, tokens and cookies no longer holds up the window.
- SQL client: the connection and database pickers are locked while a query runs or a transaction is open.

### Fixed
- **Send with environment > No environment** sends without an environment. It used the active one.
- Export: with secret values included, every exported environment has its own, not only the active one.
- Variables tab: a variable added both here and elsewhere before a save no longer shows twice.
- Insomnia import: a collection whose only environment is the base environment gets it as an environment, active for its requests. It was turned into collection variables, so no environment showed.
- Insomnia import: secret and confidential values keep their value on this computer and stay out of the committed files, and a folder's variable no longer hides the base environment's.
- Insomnia import: compact YAML exports, `{{ _['name'] }}` references and environments with an empty table are read, and requests a file does not link to any collection are reported instead of left out silently.
- Postman import: secret collection variables stay out of the committed files, and files as returned by Postman's API are read.
- Sidebar: the **Monitors** section shows monitors created, edited or deleted in the Monitors window right away, and an open Monitors window shows changes made by teammates.
- Sidebar: the **Monitors** section shows the last run's result after a workspace opens, instead of "never run", and updates after each run.
- Toolbar: the failing monitors badge counts failures from earlier sessions when a workspace opens, and no longer counts deleted or disabled monitors.
- Sidebar: **History** entries follow a request's new name and method, and go when the request is deleted.
- Collection runner: the open window shows the environment you switch to, which is the one the next run uses.
- Settings that can't be read at startup are kept as `settings.json.bak` instead of being replaced by the defaults.
- A saved tab that can't be restored no longer keeps the workspace from opening: the other tabs open, and the previous session is kept as `session.json.bak`.
- Settings and open tabs are saved even when another program, such as a virus scanner, has the file open for a moment.
- Sidebar: environments created, renamed or deleted in the environments tab show up right away.
- Variables: an environment added elsewhere appears in the tab while it has unsaved edits.
- Globals: a value you save is no longer hidden by one a script set earlier.
- SQL client: a query tab keeps its connection and database when a file is saved, when connections change, when the server can't be reached, and when its connection is missing for a while (another branch, a pull).
- SQL client: the connection and database picked for a script or saved query are remembered on this computer, so closing the tab or the app before saving doesn't lose them.
- SQL client: a saved query whose connection is missing no longer opens on another connection.
- SQL client: saving a query that was renamed or moved while open no longer makes a second file, and an open query follows a change to its file.
- SQL client: **Format SQL** and picking a history entry can be undone, text typed during a save stays marked unsaved, and Windows line endings no longer count as an edit.
- SQL client: a transaction lost with its connection is no longer shown as open.
- Restoring a workspace brings the tab that was in front to the front again when script tabs are open.
- Dropdowns: the text is centred in the box instead of sitting too high. In the Variables tab, the dropdown that sets an environment's collection is labelled **Applies to**.
- MCP server: a client that closes PostFree's question without showing it no longer counts as you refusing. The notification stays open for your answer.
- MCP server: the notification that asks you to allow something is at the top of the screen instead of the corner, and on Windows it plays a sound and flashes in the taskbar, so you don't miss it.
- MCP server: the dialog that asks for a secret closes when the client cancels its call.

## [0.8.0] - 2026-12-26

### Added
- MCP server: clients can build a whole workspace. New tools create collections and environments, add secrets and copy items; with full access they also move items and edit, activate or delete environments.
- MCP server: `create_request` and `http_request` take every part of a request: query and path parameters, form, GraphQL and file bodies, auth, settings and scripts. `create_request` also makes GraphQL, gRPC, WebSocket and the other kinds. Files and scripts need full access.
- MCP server: **Ask before sending or deleting** (Preferences > General > MCP server, on by default): you see what a client wants to send, sync or delete, and nothing happens until you allow it. The question appears in the client itself when it supports MCP elicitation, else in PostFree. A send can be allowed once, or for its host until PostFree closes.
- MCP server: clients can drive the app: select the active environment, open and close tabs, list and switch workspaces, start the mock server, manage and run monitors, and list or clear cookies.
- MCP server: clients can organize a workspace: move or delete many items at once, sort folders, find and replace text with a preview, rename a variable everywhere, find missing and unused variables, and save a response as an example.
- MCP server: clients can use the workspace's git history: status, history, field-by-field diffs, commits, branches, sync, restore, revert and discard. Changes need full access.
- MCP server: secrets are guarded. Clients can add them, or have you type them, but not read them back: secret values are masked in every result, a password or token can't be written into a shared file, and replacing or deleting a secret asks you first.
- Preferences: search the settings by name, description or page, and **Reset all…** (Data page) to go back to the defaults.
- Preferences: start on the list of workspaces instead of reopening the last one, and choose how many requests the sidebar's History keeps.
- Preferences: the auto-commit delay, and how often a workspace syncs with the server (or never on a timer).
- Preferences: turn off line numbers and automatic closing of brackets and quotes in the editors.
- Preferences: a default `User-Agent`, sending `Cache-Control: no-cache`, and the size up to which responses are formatted.
- Tabs: two open tabs of the same name show the folder that tells them apart, and the end of the tab strip has a **New request** button and a list of the open tabs.

### Changed
- MCP server: the instructions clients give their model are more complete: how to build and edit, when to ask you, and how to handle secrets.
- Tabs are taller, with a line between them and a hover colour, and the strip slides to the selected tab.
- The path above a request folds its middle folders into a **…** menu when there is little room, and the description shows as one plain line, without its Markdown marks, until you edit it.

### Fixed
- The request's name was drawn over its folders in a narrow window.
- The selected tab could be cut off after the window got narrower.
- Preferences: changes on the SQL page made after importing preferences are saved.

## [0.7.0] - 2026-12-24

### Added
- MCP server: new tools to describe the workspace, read folders and collections, read earlier responses, send one-off requests, run a collection or folder with its tests, generate code and create folders. `send_request` takes a JSONPath `filter`, so a client can read only the part of a large response it needs.
- MCP server: **Full access** (Preferences > General > MCP server, off by default) adds tools that edit and delete requests, folders and collections, set variables, import collections and run read-only database queries. An item with unsaved edits in the app is never overwritten.
- Plugins can use the open workspace: list and send requests, add collections, and read and set variables. A plugin has to declare this, and the install prompt says so in red, also when an update asks for more.
- Plugins can add tools to the MCP server, ask the user for text or a confirmation, and fill the clipboard. The plugin contract is now 1.1; plugins made for 1.0 keep working.
- Plugin authors: `dotnet build` checks a plugin with the app's own install rules and writes its `.pfplugin`, and `dotnet run` starts PostFree with the plugin loaded. The project file needs only the contract package, which brings all of it.
- Plugin authors: `plugin.json` has a JSON schema, so editors complete and check it.
- The plugin contract, the `postfree-plugin` tool and the `dotnet new` template are published to GitHub Packages and attached to releases.
- A Getting started walkthrough and screenshots in the user guide.
- An About page in Preferences (also **Help > About PostFree**) with the version, links to the documentation, the source code and the issue tracker, and the licenses.
- Set a variable where you use it: right-click a `{{variable}}` for **Set…** (or **Add…** when nothing defines it), or edit the values in the environment peek (the eye in the toolbar), which can now be searched too.
- Search matches are highlighted in the variable, header and param grids, the environment peek and the sidebar.
- Scripts: `await` at the top level, `setTimeout` / `setInterval`, `pf.sleep`, `pf.cookies` and `pf.environment.name`.
- Scripts: `pf.execution.runRequest("Log in")` runs a saved request of the collection with its auth and scripts.
- Scripts: `closeTo`, `satisfy`, `throw`, `startWith`, `endWith`, `nested.property`, `NaN` and `finite` assertions, and `pf.test.skip`.
- `{{$guid as orderId}}` uses one generated value all over a request, and keeps it as the variable `orderId`.
- Dynamic variables `$base64`, `$urlEncode`, `$jsonEscape` and `$hmac`.

### Changed
- The README is a short overview. The details are in the [documentation](https://almesalati.github.io/PostFree/).

### Fixed
- An async test (`pf.test("…", async () => …)`) always passed; it now passes or fails when it finishes.
- The counts in the response's tabs (Headers, Cookies, Tests, Console) stayed at the first response's.
- Source control: recent commits were cut off, and so was **Amend last commit** in a narrow pane.
- The start page's cards have the same height.

## [0.6.0] - 2026-12-23

### Added
- Path variables: a `:name` segment in a request's path (`{{baseUrl}}/users/:id`) gets a row under **Path variables** in the Params tab, with a value (which can use `{{variables}}`) and a description, filled in when the request is sent. Postman collections bring theirs in and out (`url.variable`), and cURL, generated code and OpenAPI export use them.
- **Extract to variable…** in the right-click menu of the URL, key-value cells, auth fields and request bodies: the selected text is saved as a variable in the request's environment, its collection or the globals (secret if you like), and replaced by `{{name}}`. **Set as variable…** does the same from text selected in a response.
- **Rename everywhere…** on a variable in an environment, the globals or a collection's variables: renames it in every environment, environment folder, collection and the globals (current values follow), every `{{name}}` in requests, folders, collections and variable values, and scripts' `pf.environment.get("name")`-style calls.
- Variable grids read `.env` files with **Paste rows** (`KEY=value`, `export`, quotes, `#` comments; in a variable editor, existing names get the new value) and copy them with **Copy rows > All as .env**.
- An environment variable named like a secret (password, token, key…) that isn't one and has a shared initial value shows a warning in place of its lock, with a tip saying the value goes to git.
- Search and replace in the environment, **Globals** and collection variable editors (Ctrl+F / Ctrl+H): search by name, initial or current value (secret values never match; the search stays while switching environments), with a match count; **Replace all** changes the values shown, optionally names too, and leaves secrets alone.
- Variable grids: Up / Down move to the same cell of the row above or below; right-click a row for **Copy as {{name}}** and **Sort by name**, and in an environment **Current values ▸** to persist current values as initial values or reset them, one or all.
- Each collection keeps its own environment: the one picked in the toolbar while working in a collection comes back when its requests are opened again (a collection's default environment still wins).
- Environments can be locked to a collection (**Lock to collection** in an environment's sidebar menu, or the collection box next to its name in the environments tab). A locked environment applies only to that collection's requests, runs and monitors; the pickers offer it only there, and opening another collection's request moves to an environment of that collection. The lock is stored in the environment file and shared with the workspace.
- The environments tab opens on an **Overview** of every environment: active or not, its collection lock, folder and variable count, with **Use** and **Edit** on each. Right-click an environment there or in the tab's list for **Set active**, **Edit**, **Duplicate** (unsaved edits, current values and lock included), **Lock to collection**, **Pin to top**, **Compare with…** and **Delete**.
- Ctrl+Click (Cmd+Click) on an environment variable opens the environment the request resolves it from, scrolls to its row and selects its value; a global goes to its row in **Globals** the same way.
- Scripts tab: a **Snippets** menu in each step's header inserts ready-made code at the caret, with its indentation and the caret on the part to fill in: 39 snippets in five groups (tests, variables, request signing and auth, flow control, other requests and output), each shown only in the stage where it works. In a post-response step of a request with a response, the menu starts with **Generate tests from the response**.
- Scripts tab: the step's code is checked for syntax errors as you type (off the UI thread, with the same parser a send uses). An error gets a wavy underline, an icon on the step's row and a bar under the editor that goes to the line when clicked. When a send fails in one of the request's own steps, that step and line are marked the same way until the step is edited.
- Script API: Chai's `keys` (with `include`, `any`, `all`), `oneOf`, `within`, `members` and `instanceOf`, chainable `include` / `contain` / `a` / `an`, and `jsonSchema(schema)` (JSON Schema validation whose failures name the paths). `pf.response.to.have.body`, `jsonBody(path, value)`, `jsonSchema` and `header(name, value)`, `pf.response.to.be.success`, `clientError`, `serverError`, `notFound`, `created`, `json` and the other status checks, and `pf.response.to.not`.
- Script API: `pf.execution.skipRequest()` in a pre-request script doesn't send the request (a collection run moves on), and `pf.info` gives the request's name and id, the event and the run's iteration.
- Insomnia import brings in the pre-request and after-response scripts of requests and folders, with `insomnia.` renamed to `pf.` (and `insomnia.baseEnvironment` to `pf.collectionVariables`); lines that use Insomnia-only APIs are named in a warning.
- Collection variables have a search box that filters by name or value; Ctrl+Click (Cmd+Click) on a collection variable now scrolls to its row, focuses its value and selects it.
- Script autocomplete suggests the names the script declares above the caret: `const`/`let`/`var` names (destructured ones too), functions, classes, and function, arrow-callback and `catch` parameters, listed first.
- **Proxmox VE pane** (View > **Panels > Proxmox VE**, `Ctrl+Alt+P`): connections in groups, each with its nodes, virtual machines, containers and templates, live (status, CPU, memory, tags) while the pane shows; a filter; quick open finds guests. The connection form tests the connection, asks to trust a self-signed certificate by its fingerprint and for a second factor, and maps each node to a saved SSH host.
- Proxmox guest actions, on one guest or a selection: start, shut down, reboot, stop and reset (asking first), suspend, resume, snapshot, with the task's progress on the row and a failure's task log one click away; clone, convert to template, migrate (with the precondition check), delete (type the name), and new virtual machines and containers on a node.
- Proxmox consoles: a guest's or node's text console in the built-in terminal, the graphical console in a VNC tab (or Proxmox's noVNC in the browser), `pct enter` / `qm terminal` through the node's SSH host, SSH to the guest itself and remote desktop to Windows guests.
- Proxmox cloud-init: a **Cloud-Init** section in a VM's details (user, password, SSH keys, addresses per NIC, DNS, upgrade on first boot; regenerate, preview the generated config, add or remove the drive), **Deploy from template…** (clone, size, cloud-init and start in one step) and **New template from cloud image…** (Proxmox downloads a Debian, Ubuntu, Rocky, AlmaLinux or custom image, imports it with cloud-init, a serial console and the guest agent, and makes it a template).
- **Cloud-init builder** for Proxmox VMs: profiles of what a VM sets up on its first boot (time zone, user with sudo and SSH keys, packages and the guest agent, SSH settings, files, commands, a reboot, any extra cloud-config YAML), with the cloud-config shown live as you type. Profiles are workspace files shared through git (`proxmox/cloud-init/`); **Apply to VM** writes one as the VM's user-data snippet over the node's SSH host and adds a cloud-init drive when needed, and **Detach profile** goes back to Proxmox's own settings.
- Proxmox storage: a node's **Storage** section lists the selected storage's content, with upload from this computer (with progress), download from a URL, the container template catalogue, backup notes and protection, and delete; a **Disks** section (SMART, wipe, GPT, new ZFS pool, LVM, LVM-thin or directory on free disks); and a connection's **Datacenter** tab with the cluster's storages: add (Directory, NFS, SMB/CIFS, Proxmox Backup Server, LVM, LVM-thin, ZFS, iSCSI, BTRFS, with a scan for exports, shares, pools and targets), edit, enable or disable, remove.
- Proxmox guest **Hardware** section: memory and ballooning, processors and CPU type, BIOS, display, machine, SCSI controller, disks, CD/DVD drives, network devices, USB and PCI passthrough, serial ports, EFI disk, TPM, unused disks, boot order and the guest agent (a container's memory, cores, root disk, mount points, network devices and features), with changes that wait for the next start shown as pending. Add, edit (or edit the raw value), detach or remove, resize and move a disk to another storage.
- Proxmox **Backup jobs** in a connection's Datacenter tab: the scheduled backups (all guests, chosen ones, all but some, or a pool's; storage, mode, compression, retention, node, notes, email), add, edit, run now, enable or disable, remove, and the guests no job covers.
- Proxmox guest **Agent** section (VMs): what the QEMU guest agent reports (OS, kernel, host name, users, file systems) and its tools: run a command and see its output, read or write a file, set a user's password, freeze, thaw and trim the file systems.
- Proxmox node administration: **Updates** (waiting packages, refresh the index, upgrade in the built-in terminal, enable or add APT repositories), **Services** (start, stop, restart, reload), **System log** (the journal, filtered as you type), **Certificates** (custom upload and removal, ACME domains, order and renew), an editable **Network** (bridges, bonds, VLANs as pending changes to apply or revert), and DNS, time zone, reboot and shutdown from the node's Summary.
- Proxmox access control in a connection's Datacenter tab: **Users** with their API tokens (a new token's secret goes to the clipboard), **Groups**, **Roles** (custom ones from Proxmox's privileges), **Permissions** (a role on a path for a user, group or token) and **Pools** (with their guests).
- Proxmox **Firewall** for the datacenter, each node and each guest: rules in order (add, edit, enable or disable, move, remove; macros, aliases and IP sets offered as you fill a rule in), options (on or off, policies, filters, logging), aliases, IP sets, security groups with their own rules, and the node's or guest's firewall log.
- Proxmox **HA** and **Replication** in a connection's Datacenter tab: the HA manager's status, guests under HA (add, edit, migrate or relocate, remove), HA groups; replication jobs with their last run and errors (add, edit, run now, enable or disable, remove).
- Proxmox version-aware features: HA rules (node and resource affinity) and a guest's failback on Proxmox 9, HA groups before; forward firewall rules, the forward policy and the nodes' nftables option on 8.3 and 8.2; pools changed through the API each version has.
- **Proxmox Backup Server** connections: datastores with their use and snapshots by namespace (protect, notes, verify, delete), garbage collection, verify, prune, add or remove a datastore, add one as a Proxmox VE backup storage, sync, verify and prune jobs (run now, add, remove), charts and tasks.
- Proxmox **Ceph** in a node's tab (health, flags, install and set up, OSDs, pools, monitors, managers, metadata servers, CephFS) and **SDN** in the Datacenter tab (zones, VNets and subnets, controllers; apply or revert).
- Proxmox **Network map**: each node's ports, bonds, VLANs, bridges and SDN VNets and the guests on them, linked by their network devices and VLAN tags, with live status and pending changes; pan, zoom, drag, fold nodes, find by name, address, MAC or tag, keyboard navigation, save as PNG, and the selected item's actions (power, consoles, edit or add network devices and interfaces, apply or revert network and SDN changes) beside the map or in its menu.
- Proxmox **New VM builder**: a step-by-step dialog (General, OS, System, Disks, CPU, Memory, Network, Confirm) with an ISO picker over the node's storages (search, upload from this computer, download from a URL), the OS type guessed from the ISO, Windows defaults (UEFI, q35, TPM, the VirtIO drivers CD), any number of disks on storages shown with their free space, a bridge picker, and the resulting configuration to confirm.
- Proxmox **New container builder**: the same step-by-step dialog for containers (General, Template, Disks, CPU, Memory, Network, DNS, Confirm) with a template picker over the node's storages (search, download from Proxmox's catalogue, upload from this computer), root password and SSH keys (this computer's added in one click), unprivileged, nesting, keyctl and FUSE, mount points as new volumes or bind mounts, IPv4 and IPv6 by DHCP, SLAAC or static, DNS, and the resulting configuration to confirm.
- Proxmox **Realms** (LDAP, Active Directory, OpenID Connect: add, edit, sync, remove), **ACME** (register accounts with a CA, DNS challenge plugins), **Resource mappings** for USB and PCI devices (used from a guest's Hardware, so it can move between nodes), each user's second factors (remove, unlock), Ceph RBD and CephFS storages, a new disk's format, and cancelling an upload.
- Proxmox details tabs: a guest's summary (with settings to edit and disk resize), metrics charts (hour, day, week), snapshots as a tree, backups (back up now, restore, delete) and tasks with a running task's log; a node's usage, charts, storages, network and tasks, and its shell.
- **Add to Hosts** and **Sync all guests to Hosts** for Proxmox guests: a host per guest (address, labels `pve` and `node:<node>`, OS, remote desktop for Windows) in the connection's hosts folder, found again by a new `source` field in the host file; hosts you made are never touched.
- Proxmox VE connections in the workspace (`proxmox/<name>.pve.json`, in groups): a cluster or node by API token or password (with a second factor), its self-signed certificate trusted by fingerprint, the password or token secret kept on this computer only.
- **VNC viewer** (**Tools > VNC viewer…**, `Ctrl+Alt+V`): VNC screens in a tab on every platform, over TCP or a WebSocket, with VNC passwords and VeNCrypt TLS. Fit to the tab or actual size, mouse and full keyboard capture (layout-independent keys on QEMU and Proxmox consoles), Ctrl+Alt+Del, clipboard sharing, screenshots, and Reconnect when the connection drops.
- **Workspace > Check variables…**: the `{{variables}}` requests use that nothing defines with an environment (double-click opens where), and the environment, global and collection variables nothing uses.
- **Default environment** for a collection (its context menu): opening its requests switches to that environment. Kept on this computer.
- **Compare with…** on an environment: two environments side by side as requests resolve them (folder variables and current values included, secrets masked), differences only or all.
- Export presets: a collection remembers its last export from the dialog (format, items, environments, file); the dialog starts with it and **Export as > Again** repeats it in one click.
- **Copy as** in the sidebar menu of a collection, folder or request: Postman, OpenAPI, Insomnia, HAR, `.http` or cURL straight to the clipboard.
- PostFree bundles: export a collection, folder or request (with the environments), database items, brokers, hosts, snippets or the whole workspace as a `.zip` of workspace files without secrets, and import one with **File > Import…**: new items are added, items you already have (by id) are kept or replaced, and items land in their folders even after a rename here.
- Shared variables for a folder of environments (**Shared variables…** on the folder): every environment in it inherits them unless it sets its own; exports include them, and **Ungroup** keeps every value as it was.
- **Defaults for new brokers…** on a message broker group: the API URL, user and virtual host a new broker in it starts with.
- **Pin to top** for environments, message brokers, database connections and playbooks: pinned ones sit at the top of their pane and lead quick open and the environment switcher. Pins are kept on this computer only.
- Quick open (`Ctrl+P`) finds message brokers and playbooks too.
- Order brokers, broker groups, database groups and connections yourself: drop rows in front of a broker or connection (or a group's top edge), with a line showing where they go.
- Select several rows (Ctrl+click, Shift+click) in the Databases, Message brokers, Scripts and Ansible panes and the sidebar's Environments, and drag them or use **Move to** to move them together; environments can be dragged onto a folder too.
- Folders for message brokers: groups that nest (`brokers/<group>/group.json`), **New group…**, drag a broker or group onto a group, **Move to**, rename and delete a group.
- Folders for environments: file an environment in a folder (`environments/<folder>/`) with **Move to** in the sidebar, open and close folders there, **New environment here**, **Rename folder…** and **Ungroup**. Environment pickers show the folder (`regions / eu / Frankfurt`).
- Folders for command snippets: a **Folder** box in the snippet dialog (`hosts/snippets/<folder>/`), and snippet menus nested by folder with **New snippet here…**.
- Playbooks in folders in the Ansible pane (`ansible/web/deploy.yml`): **New playbook folder…**, drag or **Move to** a folder, and folders that rename and delete with what is in them. Runs find `roles/` from any folder.
- Databases pane: drag (or **Move to**) groups, saved queries and diagrams between groups, not only connections; **New SQL script…** and **New script folder…**, and rename, delete and move for SQL scripts and their folders.
- **Export as** in the sidebar menu of a collection, folder or request: one step to Postman, OpenAPI, Insomnia, HAR, `.http` or a cURL script, with a notification that opens the folder.
- The Export dialog previews the files it will write (names, sizes and the start of the first), starts on the format used last, saves where the last export went, and offers **Show in folder** after.
- Ansible samples (**Add samples** in the Ansible pane and its menu, **Workspace > Ansible**): three playbooks, a role with a template and a handler, and inventories for this computer and the `docker/sshd` lab. They need no root, a second run changes nothing, and they pass the builder's checks without a warning.
- `docker/sshd` servers can run Ansible: `ansible-core` on them to use one as the control host, Python for the modules, and a key that lets one reach the other. Their host key stays the same when the image is rebuilt.
- Context menus show the keys that do the same (Enter, F2, Delete, Ctrl+D, F5) in the Hosts pane and table, Databases, Ansible, Scripts, Brokers and the file browser, as the sidebar's do; menus write keys as the shortcut list does ("Enter", not "Return").
- A host's menu copies its name, address, `user@address` or ssh command; a selection of hosts copies their addresses, one per line.
- SSH asks for the passphrase of an encrypted private key when none is stored (or the stored one is wrong), as `ssh` does, with **Remember it on this computer**; an unlocked key isn't asked for again this session. **My default keys** asks for encrypted default keys instead of skipping them silently.
- SSH asks for the password when none is stored and the server wants one, once per session.
- Terminal tabs show **Connecting to …** while they connect, and a failed connection is an error with **Try again** and the reason (sign-in refused, connection refused) instead of a neutral "Ended".
- The file browser says when a remote folder is empty or nothing matches the filter.
- The file browser has back and forward (`Alt+Left`, `Alt+Right`, the mouse's back and forward buttons) and `Alt+Up`; going up or back selects the folder you came from.
- File browser bookmarks: the star button or `Ctrl+D` bookmarks a folder, kept on this computer per host; its menu also lists the folders opened recently.
- The file browser's path bar takes paths relative to the current folder and `~/…`; a file's path opens its folder with the file selected, and the file in the editor.
- File browser: **Move to…** (`F6`), **Open terminal here**, `F7` for a new folder, `Alt+Enter` for permissions, `Ctrl+Shift+C` to copy paths, `Ctrl+H` for dot files, and type-to-filter (`Ctrl+F`, or start typing in the list; `Esc` clears).
- The file browser's status line shows how many items are selected and their total size.
- Quick open (Ctrl+P, the toolbar's **Go to…** box) also finds the workspace's hosts and database connections: Enter connects a host (as a double-click in the Hosts pane does) or opens a query on a connection.
- Left arrow in the Hosts and Databases panes moves to the parent folder, as in the sidebar.
- SSH trusts the host keys in `~/.ssh/known_hosts` (plain or hashed names), so servers already trusted in OpenSSH aren't asked about again; a key that differs from OpenSSH's is warned about as changed. The file is only read.
- `docker/sshd`: two OpenSSH servers (one reachable only through the other) and encrypted test keys in every format, for trying the Hosts features locally.
- A collection's or folder's page has its sidebar menu: right-click its header, press the context-menu key or Shift+F10 there, or use the **More actions** button next to Save.
- Collection and folder **Overview** is Markdown: the description shows rendered (headings, lists, links, code, tables, task lists) in the app's theme, and **Edit** shows its source.
- Workspace **Home**: right-click a collection (or the context-menu key) for its menu, as in the sidebar: rename, duplicate, delete, run, export and the rest.
- Preferences > Scripting > **Scripts update initial values**: `pm.environment.set` also writes the shared initial value of the variable (added when the environment lacks it), not only your current value. Secret variables are never written. Off by default.

### Changed
- JSONPath filtering uses JsonPath.Net 2.2.0, the last version under the plain MIT license.
- Ctrl+Click on a variable now outlines its row in the editor until focus moves to another row.
- A new environment (environments tab or sidebar) is locked to the collection being worked on; the environments tab lists each environment's collection, and its Overview groups environments by collection.
- The toolbar's environment picker lists only the environments that apply to the current collection, those locked to it first, with a lock icon on them; the peek's **Edit** opens the active environment itself.
- Script errors start with the line they happened on (`Line 3: token is not defined`); for a failed `pf.*` call such as an assertion, the line of the call.
- A request or folder tab's hover card is laid out in parts: the method and name, the folders it's in, the URL as written and as it would be sent with the active environment (secrets masked), then unsaved or pinned. It wraps at a readable width and is built as it opens, so it follows edits.
- The selected document tab is easier to spot: it takes the page's background and an accent line on top (grey while another pane has focus); the selected tool tab gets the same line. The rule under the tab strip is now a neutral hairline.
- Lists that refresh in place (the Hosts pane, the Proxmox VE pane) update only the rows that came or went when changes are far apart, instead of every row between them: a guest leaving one node and another arriving on a second costs a few milliseconds on a 500-guest cluster.
- The scripting API is now `pf` (`pf.test`, `pf.environment`, `pf.response` and the rest). Scripts that use `pm` keep working, Postman imports rename `pm.` to `pf.`, and Postman exports rename it back.
- The Databases pane shows SQL scripts in their script folders instead of one flat list.
- The command palette opens over the toolbar's **Go to…** box instead of the middle of the window, which on a wide window was far from it. Its footer shows the keys as keycaps with the number of results, and the placeholder fits.
- Tab menus have icons and leave out what doesn't apply to the tab (Copy URL on a terminal, git history without git, Split with one tab) instead of greying it.
- The hosts table's menu no longer offers **Sort by name** (the table sorts by its columns).
- Stop and Cancel buttons use a filled stop icon, so it no longer looks like an empty checkbox.
- The sidebar's collection picker shows the request count as a bare number, as folders do, so a narrow sidebar keeps room for the collection's name.
- The sidebar's pane switcher shows icons only (the pane's name is its header and the tooltip), so every pane fits a narrow sidebar.
- Ansible run tabs keep **Run**, **Cancel** and the command line in view under the form instead of at the bottom of its scroll.
- The Ansible task list's toolbar wraps as two groups, so Move up and Move down stay side by side.
- Query plans open with the selected step in view.
- Empty states on the workspace home and in Pull requests are centred like the rest.
- The file browser sorts names with numbers by value (`file2` before `file10`) and marks the sorted column with an arrow; a refresh, a new sort or a change keeps the selection, and a new folder or a renamed file is selected.
- A remote folder that can't be opened shows a warning with the reason instead of a line in the status bar; the list shows a spinner while the first listing loads.
- Param, header and form-field descriptions stay one line in the grid; the button at the cell's end opens the whole description in a Markdown editor with a rendered preview (tables, lists, code, links).

### Fixed
- The third-party notices (**Help > About PostFree > Licenses**) include the licenses of PDFium and the libraries built into it, HTML-Renderer and CryptoJS.
- A request changed by a teammate (or on disk) no longer loses its disabled query params and response schemas when it reloads.
- A collection's default environment no longer shows up as a `{{defaultEnvironment}}` collection variable.
- Creating a Proxmox virtual machine from the New VM builder no longer ends the app; the New VM and container builders create exactly what was picked when **Create** was pressed.
- Changing a RabbitMQ user's tags without entering a password works on RabbitMQ 4.4 again (it failed with "The given key was not present in the dictionary") and keeps the password.
- The CBOR and YAML packages are updated for security advisories: System.Formats.Cbor to 10.0.16 (GHSA-vmv3-wvjp-wqpj, GHSA-jhxf-6qff-p2jg) and YamlDotNet to 18.1.2 (GHSA-r5w3-c3gf-w53h, a crafted YAML file could crash the app). The server's ASP.NET Core Identity packages are updated to 10.0.16 (GHSA-47j5-f64q-w7xc, GHSA-fq9x-gv3c-8fxr).
- The HTML preview showed some pages blank, for example error pages that lay their body out with flexbox. Pages in modern CSS now show with their colours, sizes and backgrounds: CSS variables, `rem` sizes, `hsl()` colours, the `background` shorthand and HTML5 elements like `<main>` and `<section>` are understood; flex and grid layouts show as stacked blocks; and embedded web fonts are skipped, so such pages also lay out faster.
- Context menus were cut off on the right: the shortcut keys sat at the menu's edge and the submenu arrows were missing; a menu now fits its longest entry, its keys and its arrows, and a submenu opens right beside its entry.
- Duplicating a request (or pasting a copy) copies it as its open tab shows it, unsaved edits included, instead of the last saved file; the tab's **Duplicate** opens the copy every time.
- Switching the gRPC method no longer leaves the previous method's message in the editor (which only showed "unknown field" errors): each method keeps its own message in the tab, a method not used yet starts from its template, and one with the same input type keeps the message.
- Saving a SQL script or saved query no longer clears the connection picked in its tab.
- A new host, database connection, broker or Proxmox connection named like one already in its folder no longer fails to save: its file gets " (2)".
- The message broker topology map of a large virtual host shows and repaints faster: routing-key labels out of view are no longer laid out, and binding curves are kept between repaints.
- Copying a long value from the response body (a JWT, a base64 string) no longer adds line breaks inside it. Lines over 1,024 characters are still split on screen to keep the editor fast, but copy and **Open in Developer tools** now get the original text.
- `lineinfile`, `blockinfile` and `replace` accept `mode`, `owner` and `group` without a warning, as Ansible does.
- Sending a request again no longer draws the spinner and **Cancel** over the previous response.
- **Explain** on a SQL query could fail with "Visual was invalidated during the render pass" when the plan first showed.
- Preferences opened with the SQL page drawn under the General page.
- Ansible YAML kept its light-theme colours after switching to the dark theme, which made keys unreadable.
- The Racks page cut off its description and empty-state text and hid **New rack** off screen.
- Hosts imported from an ssh config written with doubled backslashes (`C:\\Users\\me\\.ssh\\id_ed25519`) keep the key path as ssh reads it.
- The console reads "1 error" and "1 warning", and Ansible inventory groups "1 group", instead of "1 errors" and "1 group(s)".
- An environment value set by a script (`pm.environment.set`) while the environments tab had unsaved edits stayed hidden there, and saving the tab (or saving it when closing the app) put the old value back. The tab now shows script changes in the rows you haven't edited and keeps them when saved.

## [0.5.0] - 2026-11-05

Plugins: install local `.pfplugin` packages and manage them in an Extensions window, with commands, panes, tabs, Preferences pages, status bar items, request menu entries, response viewers, Remote hosts actions, request hooks and importers, plus a template and tools for plugin authors. Remote hosts: a full-page hosts table, folder defaults, bulk sign-in, drag to reorder and a selection card.

This is the first published release since 0.3.0, so it also includes everything in 0.3.1 and 0.4.0 in [CHANGELOG.md](https://github.com/almesalati/PostFree/blob/main/CHANGELOG.md): remote operations (saved SSH hosts with tunnels, terminals, SFTP, server management and remote logs, command snippets and broadcast, remote desktop, an Ansible playbook builder) and collaboration server logs, files and health.

### Added
- **Plugins**: install a local `.pfplugin` file from **Tools > Extensions…**, where you enable, disable and uninstall plugins too; changes apply after **Restart now**. A plugin can add commands with shortcuts, sidebar panes, tabs, Preferences pages, Remote hosts actions, importers for other file formats, and request hooks that see and change what a request tab sends. The install prompt lists all of it and warns plainly: plugins run with your full permissions and there is no sandbox. Start with `--no-plugins` for a safe mode that runs none of them; a plugin that stops the app while loading is disabled at the next start, with a message. To write your own, start from `samples/PostFree.Plugins.Sample`.
- **More for plugins to add**: status bar items, right-click entries on requests, and custom viewers for response content types. A plugin can also read the workspace's and environment's names and the selected request's name, method and URL, without resolved values, headers or bodies.
- **Extensions window**: search and a state filter. A plugin command that takes a while shows in the status bar with **Cancel**. An update reads *Update Hello from 1.0.0 to 1.1.0* and lists what is new, with the full warning if it adds request hooks. Uninstalling can also delete the plugin's data.
- **Tools for plugin authors**: a `dotnet new postfree-plugin` template that builds a working `.pfplugin`; a `postfree-plugin` command that gives the app's install verdict on a folder or package, warns about what would fail later, and packs a build output; and `--plugin-dev <folder>`, which runs a plugin from a copy of its build folder for one session, so the folder stays free to rebuild, with a banner and a label in the Extensions window. The template and the tool are packed from the repository for now.
- **Remote hosts: a card under the list** says what is selected. For a host: its address, jump hosts, folder and description, with a button for each thing you can do on it. For a folder or several rows: how many hosts, with **Terminals**, **Run…** and **Organize**.
- **Remote hosts: placing by drag and drop**: onto a host or the top edge of a folder places in front of it, with a line or outline showing where it lands; onto **Favourites** adds to favourites. **Sort by name** on a folder, and **Move to > New folder…**. Only the files whose position changed are rewritten, so a move stays small in the workspace's git history.
- **Remote hosts: Sign-in and jump host…** sets the user, sign-in, key file, password and jump host of many hosts at once and changes only what you fill in.
- **Remote hosts: a status line** with how many hosts there are and how many answer, a **Down** filter for the ones that don't, and **Clear** for the search and filters; a message and a way back when nothing matches.
- **Remote hosts**: search also covers the environment and the folder, and several words must all match (`prod web`). A button collapses or expands every folder, and collapsed folders stay collapsed in the next session. The host dialog's Labels box completes the labels other hosts use.
- **Hosts table**: every host in a tab for managing many, with sortable, resizable columns you can choose, the pane's search, chips and Down filter, and **Terminals**, **Run…**, **Run playbook…**, **Organize** and **Delete…** on the rows selected there. Open it from the pane, Workspace > Remote hosts or the command palette.
- **Folder defaults**: a folder can hold the user, port, sign-in, key file, jump hosts, environment and labels a new host in it starts with, filled in where you can change them (nearest folder first). **Apply to the hosts in this folder…** sets them on the hosts already there after saying how many change and what. Saved in `group.json`, never with a password.

### Changed
- **Remote hosts**: each host's row shows its address and labels under its name. Filter chips stop at two lines and scroll, so the list keeps its room. The host menu is grouped (**Organize**, **Copy**), with what you do on the host first. **New folder** in the toolbar goes into the selected folder.
- **Host dialog**: **Test connection**, its result and any error stay in view above Save, whichever sections are open; sign-in methods have plain names; jump hosts have their own section, and sections that hold something start open.
- **Remote hosts are faster with many hosts** (measured with 3,000): the pane updates about 3.5 times sooner after an edit (about 1,050 ms to 290 ms), and adding a favourite or opening a host takes a third of the UI-thread time or less.

### Fixed
- A request, collection or folder with a name like `NUL` or `COM1` no longer opens a device on Windows: its file gets a safe name instead.
- The first notification after the app starts is no longer lost. It was silently dropped in every session.
- **Remote hosts**: right-clicking a host with SSH, or a selection with one, no longer closes the app. The **Organize** and **Snippets** menus no longer open empty.
- Saving no longer fails with "Access to the path is denied" and loses the change when a virus scanner, the search indexer or git has the file open for a moment (Windows). Applies to workspace files, settings and local state.
- **Remote hosts**: a multi-selection is kept after a bulk edit instead of being lost. Selecting a folder and a host inside it no longer moves them apart. Dragging a row that isn't selected moves that row. A host added or edited while the pane shows gets its reachability dot without a refresh; a newer check no longer leaves other hosts stuck on "Checking…"; an address with an unset variable is no longer reported as down. Dropping a host on Favourites or Recent no longer moves it to the top level. Deleting a host others jump through names them first. **Run a command…** is no longer offered for a host with remote desktop only.

## [0.4.0] - 2026-11-04

Remote operations: saved SSH hosts with tunnels, terminals (local and over SSH), SFTP with edit in place, server management and remote logs, command snippets and broadcast, remote desktop, an Ansible playbook builder, and collaboration server logs, files and health.

### Added
- SQL errors are underlined in the editor: the token the server points at (for SQLite, the token or the missing table or column its message names), or the whole statement, with the message on hover. A position after a `{{$prompt}}` now points at the text as typed.
- The SQL editor shows the statement `Ctrl+Enter` runs with a light wash when it holds several.
- The **Databases** sidebar lists the script library's SQL scripts under **SQL scripts**; double-click one to open it.
- **Server administration: Logs**: the collaboration server's recent log (kept in memory, `Logs:Capacity` entries), with minimum-level chips, category and text filters, older pages on demand, new entries live through the realtime hub (follow, pause and resume), a details pane with the exception and stack trace, copy and export to a file. Tokens, passwords, connection-string secrets and authorization values are masked before an entry is stored.
- **Server administration: Files**: read-only browsing of the server's data (workspace repositories and their mirrors, named by workspace) with a breadcrumb, a text preview in the code editor, git objects shown as metadata only, and download. Paths can't leave the data folders or follow links; config and key files are never shown.
- **Server administration: health and maintenance**: the Overview shows database connectivity and latency, free disk space, server memory, GC, threads, CPU time, requests and errors per minute and the realtime connections (who is connected, to which workspaces), refreshed every 5 seconds while it is shown; Workspaces shows each repository's size, mirror size, last commit, branches and objects, with **Run git gc**.
- **Remote hosts (SSH)**: a sidebar pane to organize the machines you reach over SSH and remote desktop (`Ctrl+Alt+H`; Workspace > **Remote hosts**). Hosts and folders are workspace files under `hosts/`; passwords, key passphrases and trusted host keys stay in `.postfree/`. Folders with drag and drop, fuzzy search, environment and label chips, coloured label pills, favourites and recents, a reachability dot (a cached TCP check), bulk labels, environment and folder for a multi-selection, duplicate, and import from `~/.ssh/config` (with `ProxyJump`) and from the infrastructure inventory. The host dialog covers password, key file, keyboard-interactive and default-key sign-in, jump hosts, labels, environment, OS, a link to an inventory item, remote desktop settings and saved tunnels, with **Test connection**. New host keys are shown by their SHA256 fingerprint and trusted on first use; a changed key stops the connection with a warning.
- **Server management (SSH)**: **Manage server** in a Linux host's menu opens a server tab: an overview (system, kernel, uptime, CPU, filesystems, addresses), a health summary (full disks, high load, swap and memory pressure, failed units) and live CPU, memory, network and disk I/O charts from one batched read of `/proc` every few seconds while the tab shows; systemd services, failed first, with status and journal, start, stop, restart, reload, enable and disable; a top-like process list (sort, filter, tree, terminate or kill); listening ports with their processes and **Open tunnel**; Docker containers with start, stop, restart and logs. Changes go through sudo with the host's stored password on standard input (never in the command line), or passwordless sudo; on production hosts destructive ones ask first.
- **Remote logs**: **Logs** in a host's menu opens a log view of the journal (unit, priority, since, until, this boot), a log file (`tail -F`, picked from `/var/log` over SFTP) or a container's log, following new lines. Several sources, on several hosts, merge into one list by time. Levels are read from the journal priority, JSON lines, nginx and Apache access and error logs, syslog and level words, and coloured; level chips, text or regex search with highlighted matches, follow, pause, jump to a time, wrap, copy and export. Lines are parsed off the UI thread and applied in batches; the view keeps the newest 50,000.
- **SSH tunnels**: local, remote and dynamic (SOCKS) port forwards saved per host, started and stopped from the host's menu, listed in the Remote hosts pane while they run (a failed one says why), and closed with the workspace.
- **Terminal**: terminal tabs running your shell in the workspace folder (Tools > **New terminal**, `` Ctrl+Shift+` ``; **New terminal with** picks PowerShell, Windows PowerShell, Command Prompt, Git Bash or a WSL distribution on Windows, your login shell, bash, zsh or fish on macOS and Linux, and remembers it). xterm-compatible, so vim, htop, less and tmux work: 256 and 24-bit colour, the alternate screen, mouse reporting, bracketed paste. Select with the mouse (double-click a word, triple-click a line), copy and paste, find in the history (`Ctrl+Shift+F`), Ctrl+Click links (also OSC 8 links), Ctrl+wheel text size, a scroll bar over 10,000 lines of history, the title the program sets, and the exit code with **Restart** when the shell ends. Colours follow the light and dark themes. Output is parsed off the UI thread and drawn once per frame, so `cat` of a large file doesn't stall the window.
- **Remote desktop (RDP)**: Tools > **Remote desktop…** (`Ctrl+Alt+R`) connects to a Windows computer or server. On Windows the session runs in a tab (the Remote Desktop client built into Windows): fit to the tab and follow its size, a fixed size or full screen (all monitors), colour depth, clipboard, drive, printer and sound redirection, RD Gateway, Network Level Authentication, the console session, connection tuning; Ctrl+Alt+Del, full screen, disconnect and reconnect, and why a connection failed. On macOS it opens Windows App, on Linux FreeRDP (password on its standard input) or Remmina, and says what to install when none is there. Recent targets and optionally saved passwords stay in `.postfree/`; passwords are never written to a `.rdp` file.
- **Ansible**: an **Ansible** sidebar pane (`Ctrl+Alt+A`; Workspace > **Ansible**) builds playbooks, YAML inventories and roles from forms, saved as plain Ansible files under `ansible/` that `ansible-playbook` runs as they are (deterministic YAML; keys it doesn't know, quoting and the leading comment are kept; existing playbooks and inventories import as they are). Plays with hosts, become, vars, vars files and roles; task lists with drag to reorder, blocks with rescue and always, and handlers; an add-task picker with fuzzy search over a catalog of common modules (packages, services, files, users, commands, git, downloads, cron, mounts, sysctl, firewalls, Docker…), each with a typed form (required marks, inline errors) and a free-form fallback for any other module; when, loop, register, notify (completed from the handlers), tags, become, delegate_to and more under Advanced; `{{ ` completion of the play's and inventories' variables; a live YAML preview with an **Edit YAML** escape hatch; and a problems list (missing arguments, unknown modules, notify without a handler, undefined variables).
- Ansible inventories: groups, hosts and their variables, and **Import hosts** from the infrastructure inventory. Roles: tasks, handlers, defaults, vars, templates and files.
- Ansible runs: on this computer, in a WSL distro or on a control host over SSH, with inventory, limit, tags, extra vars, check mode and verbosity; become and vault passwords optionally remembered in local state and handed to the run on stdin, never on a command line. The log streams, and a results view shows each task's outcome per host and the play recap; Cancel stops the run. **Export** writes a playbook with its roles and inventories as a zip that runs anywhere.
- **Remote desktop from saved hosts**: hosts with remote desktop get **Remote desktop** in the Remote hosts pane (double-click for a host with remote desktop only), Windows hosts without it **Enable remote desktop…**. The host dialog gains the RDP password (kept in `.postfree/`; asked when missing, with **Remember the password**) and per-host display, RD Gateway, clipboard, drive and console-session options saved in the host file. A host behind jump hosts connects through an SSH tunnel to its RDP port that stops when the session tab closes. Hosts with remote desktop only no longer need SSH fields, and their reachability dot and **Test connection** check the RDP port.
- **Ansible on a control host over SSH**: pick any saved SSH host with Ansible installed (remembered per workspace). Each run copies `ansible/` into a private temporary folder there over SFTP, streams the output, passes the become and vault passwords on stdin, stops the remote process group on **Cancel**, and removes the folder afterwards, also after a failure or a cancel.
- **The saved hosts as an Ansible inventory**: **Saved hosts (Remote hosts)** as a run's inventory (generated for the run, no file written) and **Import hosts > Remote hosts** in the inventory editor: groups from folders, labels and environments, with `ansible_host`, `ansible_port`, `ansible_user`, the key file and `ProxyJump` for jump hosts; passwords are never written. **Run playbook on these hosts…** in the Remote hosts pane limits a run to the selected hosts.
- **SSH terminal**: **Open terminal** on a host (or double-click it) opens a terminal tab with a shell on the server, at the tab's size and resized with it; several terminals share the host's connection and its jump hosts. The tab shows the shell's exit code, or why the connection ended, and **Restart** reconnects. **Open terminals** opens one per selected host.
- **SFTP file explorer**: **Files (SFTP)** on a host opens its files in a tab: a breadcrumb path bar (type a path with `Ctrl+L`), a folder tree, a file list with size, modified time, permissions and owner, sorting, a filter and hidden files; new folder and file, rename, delete, a permissions dialog and copy path. Upload by dropping files or folders from the file manager or with a picker, download to a folder or by dragging files out; a transfer queue shows progress and speed, cancels and retries, and asks to overwrite, keep both or skip when a file exists. Listings are read in the background and cached per folder.
- **Edit remote files in place**: a file opens in the code editor with highlighting by extension; Save writes it back atomically (a temporary file renamed over it, permissions kept) only if it didn't change on the host since you opened it, otherwise the tab shows the diff with **Overwrite** and **Reload theirs**. Large and binary files are caught before they open.
- **Command snippets**: saved commands shared with the workspace (`hosts/snippets/`), with `{{variables}}` from the active environment and prompts for the missing ones; run one in the active terminal from the Remote hosts pane's **Snippets** button or a terminal's menu.
- **Run a command on many hosts**: on the selected hosts, a folder, or every host with a label or in an environment, a set number at a time, with a row per host (status, exit code, time, output), **Failed only**, **Rerun failed**, cancel, copy and CSV export. Hosts in production are confirmed first.

### Fixed
- Saving a SQL script of the library no longer drops its connection when the tab was reopened before the connections loaded (it waits for the connection, and Save keeps it).
- **Run alone** asks for a statement's `{{$prompt}}` values again instead of reusing the filled-in text, so answers (secrets too) no longer reach the query history.

## [0.3.1] - 2026-11-04

A script library with folders (JavaScript modules for `require('scripts/…')` and SQL scripts), typed values asked when a SQL query runs, the query plan diagram as an editor, and script variables you can see.

### Added

- **Values asked when a SQL query runs**: `{{$prompt "Label"}}` in a query opens a dialog on Run, Run all and Explain, with typed fields (text, number, whole number, date picker, date and time, yes/no checkbox, a drop-down of `options=`, raw, secret). Each value is written in as a quoted, escaped literal of its type (empty: `NULL`), so it can't change the statement; non-secret values are remembered on this computer. **Prompt** in the query toolbar inserts one of each type. Typed prompts work in requests too.
- **Script library**: a **Scripts** sidebar pane (`Ctrl+Alt+J`; Workspace > **Scripts**) shows the workspace's `scripts/` folder as a tree of folders, JavaScript modules and SQL scripts, with new module, SQL script and folder, rename (`F2`), drag and drop between folders (or **Move to folder…**), delete and copy `require(…)`. Any request script loads a module with `require('scripts/folder/name')` (CommonJS `module.exports`, relative `require('./x')` inside modules, one load per run), and typing `require('` suggests the library's modules and the bundled libraries; a module opens in an editor tab with script autocomplete, a SQL script in a query tab that saves back to its file. The files are plain `.js` and `.sql`, shared through git, and teammates' changes show up live.
- SQL query toolbar: **Open** lists the workspace's saved queries (by group) and opens one in its own tab, then the script library's SQL scripts; the Save dialog says where saved queries go and how to open them.

### Changed

- **Query plan diagram as an editor**: drag a node to move it (its arrows follow) and **Reset layout**; zoom buttons with the zoom level, **Fit**, and `+`, `-`, `0` keys. Clearer reading: arrows point into the step they feed and are labelled with their rows, each card has a share bar and no longer cuts its last line, hovering lights a node's arrows and shows its details, and the side panel explains the diagram while nothing is selected (the hint no longer covers the plan).

### Fixed

- Script variables are visible: after a Send or a run, the console says what a script set or unset and where (environment, globals, collection; secrets masked), and the toolbar's environment peek lists keys a script added with `pm.environment.set` and, with no environment selected, the values kept for **No environment**.

## [0.3.0] - 2026-11-04

A SQL client for PostgreSQL and SQLite with query plans and database diagrams, a RabbitMQ management client with a health panel and an editable topology map, network home, host monitor and traffic tabs, a rack builder for the infrastructure inventory, and variable autocomplete in every input.

### Added

- **Message brokers (RabbitMQ)**: a management client with the pages of the RabbitMQ management plugin, updating live (sidebar **Message brokers** tab, `Ctrl+Alt+M`; Workspace > **Message brokers**). Brokers are workspace files under `brokers/`; passwords stay in `.postfree/`. Overview with totals, ten-minute charts (queued messages, message rates, deliveries, data rates, disk I/O; one axis per chart with a legend of current values, and the values at any moment on hover), a card per node with usage bars for memory, disk, file descriptors, sockets and Erlang processes (alarms marked), listeners and contexts; a **Topology** map of a virtual host's routing (exchanges, the exchanges they feed, queues, bindings with their routing keys, queue depth; hover to trace a node's bindings, double-click to open it); connections and channels with their pages and **Close** with a reason; exchanges and queues / streams with their pages, add (queue types and x-arguments with help), delete, purge, **Get messages**, **Move messages**, bind and unbind; publishing with publisher confirms; a live tail of an exchange or a stream; the firehose tracer; users, virtual hosts, permissions, topic permissions, policies, operator policies, limits, feature flags, deprecated features and the cluster name; definitions export and import with a preview of what changes; shovel and federation pages when those plugins are on. Only the page on screen refreshes (5 s, 2 s on a queue's or exchange's page, adjustable), its reads go out together, hidden tabs and a minimized window don't refresh, and an unreachable broker is retried less often.
- **Message brokers: health, cues and management**: a **Health** panel leads the overview (the broker's health checks, nodes down or partitioned, resource alarms and how close they are, queues not running or holding messages nobody consumes, blocked or throttled connections, unroutable messages, deprecated features), each problem linking to its list. Lists show state dots, depth bars and a ten-minute trend line per queue, and warn on a queue with ready messages and no consumer. Right-click any row or topology node for its actions (open, publish, bind, move, purge, delete, close, copy name); `Delete` and `F2` delete and edit. Typing a filter offers bulk actions on every match (purge, delete, close), with a confirmation that shows the count. Cluster operations: rebalance queue leaders, reset statistics, restart a virtual host on a node, close every connection of a user or a virtual host; a node's page shows where its memory goes. The policy form starts from presets (dead-lettering, TTL, max length, delivery limit, stream retention, leader balancing, alternate exchange, federation).
- **Message brokers: topology editor**: drag the map's exchanges and queues to arrange it; bindings follow, the layout is kept per broker and virtual host on this computer, and **Reset layout** goes back to the automatic one.

- SQL results grid: **Load full value** (right-click menu and value viewer) reads a value cut at 256 KB again whole by its row's key, when the column comes from a table whose primary key (or SQLite `rowid`) is in the result; otherwise the viewer says why. Screen readers see the grid as a data grid (row and column counts, column headers with types, the cells in view, the focused cell's value read as you move), and the keyboard gains `Ctrl+Arrow`, `Shift+F10` and Tab out of the last column.
- SQL GUIDs: `uuid`, `guid` and `uniqueidentifier` columns, and 16-byte BLOB ids, show, copy, export, sort and filter as GUID text; the data editor's **Set new UUID** (`Ctrl+Shift+U`) fills the selected cells of a UUID column.

- **Ctrl+PageDown** / **Ctrl+PageUp** go to the next / previous tab in tab order, wrapping around (Ctrl+Tab keeps the most-recently-used order); both can be rebound in Keyboard preferences.
- Developer tools: the input and output of a tool and of a recipe are code editors with JSON and XML syntax highlighting (picked from the text), line numbers, find (Ctrl+F) and folding-free word wrap.
- **Rack builder** in the infrastructure rack view: **New rack**, drag a device to another unit or rack, drag hardware from **Not in a rack** onto a unit (a dashed outline shows where it lands and turns red where it doesn't fit), double-click an empty unit to add a device there, and right-click for **Add hardware at U…**, **Edit** and **Remove from rack**; every move is saved to the item's file at once.
- **Variable autocomplete in every input that takes `{{variables}}`** (URL, params, headers, auth, form fields, the request body and message editors): **Ctrl+Space** inserts a `{{name}}` at the caret, typing `{{` suggests names as you type, with fake data and the `infra.` submenu; ↑/↓ pick, Enter or Tab accept.
- **`pm.tools`** in scripts: `find(query)` and `options(toolId)` to discover tools and their options, autocomplete of tool ids in `run`, `result` and `options`, and shortcuts `hex`, `url`, `html`, `formatJson`, `minifyJson`, `jsonPath`, `jsonToYaml`, `yamlToJson`, `csvToJson`, `jsonToCsv`, `xmlToJson`, `jsonToXml` and `case` (JSON inputs take a string or a value; JSON outputs come back parsed).
- **Network home** tab (**Tools > Network > Network home**): this computer's status (online, address, adapter, gateway, DNS) and live traffic chart, a **Check a host** box (Enter pings it; **Connect** opens the TCP console, **Ports**, **TLS**, **Check all**, **Monitor**) with recent hosts, and a tile per network tool.
- **Host monitor** tab: check many remote hosts at once (one per line or comma separated; `host`, `host:port` or a URL): ping, the service port and, on 443, the certificate's expiry and trust; **Check now** or **Start monitoring** every 5 s to 5 min, with each host's state (up, degraded, down), latency, average, min, max and loss, a latency chart of the last 60 checks, a slow threshold, and an events log of every state change. The list is kept between sessions.
- **Traffic & connections** tab: live download and upload of all adapters together and of each one (charts of the last two minutes, peaks, totals since opened, packets per second, link speed, errors and discards), pause, and this computer's TCP connections and TCP/UDP listeners with counts by state and a filter.
- Developer tools open on a **Home** tab: pinned and recent tools, and a card per category with its tool count and first tools (a card opens the category); the last tool used is one click away on the **Tool** tab. The Tools tab's **Network** list adds Network home, Host monitor and Traffic & connections.
- **Network overview** adapter cards show live download and upload with a two-minute chart.
- **Infrastructure inventory** home: a card per category (hardware, systems, services with how many are up and down, networks) that filters the list, column headers, a right-click menu on an item (**Open**, **Ping and check** its address in Ping & ports, **Add to Host monitor**, **Duplicate**, **Delete**), and **Add hardware**, **Import from a network scan** and **Import YAML** on the empty inventory.
- The sidebar **Network** pane has a **Ping a host or IP** box (Enter pings it in Ping & ports, the plug button opens a TCP console) and a live traffic line and chart in its status card.
- **Databases (SQL client)** for PostgreSQL and SQLite (sidebar **Databases** tab, `Ctrl+Alt+D`; Workspace > **Databases**):
  - **Connections, groups and saved queries** are workspace files under `databases/`, synced with git and live collaboration. Passwords and SSL key passphrases stay in `.postfree/`. Any connection field may use `{{variables}}` of the active environment. The **New connection** dialog has **Test connection**, the SSL mode, a file picker and **Create new** for SQLite, and **Advanced** settings in a property grid: timeouts, keepalive, search path, SSL certificate files, pooling, statement timeout, rows per fetch, confirmation of destructive statements, and SQLite pragmas.
  - **Explorer** that reads the server only as you expand it: databases, schemas, tables, views, materialized views, functions, sequences, indexes, triggers, types and columns. It has a filter and right-click actions: new query, view data, properties, generate DDL, refresh, copy name, and drop (with confirmation). Drag connections between groups.
  - **Query tabs** with SQL highlighting and schema-aware autocomplete: tables, aliases' columns, schemas, functions and keywords, as you type and on `Ctrl+Space`. `Ctrl+Enter` runs the selection or the statement at the caret; you can also run all, cancel, and get several result sets. Messages and server notices show with row counts and timing, and the caret jumps to an error. Also: fetch more, local query history, saved queries, and a formatter.
  - **Autocomplete that follows the query's structure:** CTEs (`WITH` / `WITH RECURSIVE`) are offered as tables with their columns, derived tables `(SELECT …) AS sub` offer the subquery's columns, a subquery sees its own tables and the outer aliases, and `INSERT INTO t (…)`, `UPDATE … SET`, `DELETE … USING`, `JOIN … USING (…)` and `RETURNING` offer the right columns. **Format SQL** indents subqueries and CTE bodies, puts a long select list one item per line, lays out `CASE`, keeps comments and literals exactly, and gives the same text when run again.
  - **Results grid** that draws only what is in view and understands types: NULL apart from empty text, JSON with a badge, binary as its detected type and size, arrays, booleans, exact numerics, and local time for timestamps with a zone. Columns show their type, size themselves and can be resized. Sort and filter respect the types. Copy as TSV, CSV or JSON; export CSV or JSON, with JSON values nested and binary as Base64.
  - **Value viewer:** formatted JSON with a tree, highlighted XML, a hex dump with image and text previews for binary, and array items. Save a value to a file or load it from one.
  - **Table data editor** with paging, a WHERE filter and server-side sort. Edits, inserts and deletes stay pending and highlighted. **Save** shows the generated SQL and runs it in one transaction, with parameters. A table without a primary key is read-only and says why.
  - **EXPLAIN** as a tree with cost, estimated and actual rows, own time and hot spots. ANALYZE runs inside a transaction that is rolled back. SQLite shows its query plan.
  - **Object properties** in a read-only property grid (owner, size, row estimate, tablespace, options, comment), with columns, constraints and indexes, and the generated `CREATE` script.
  - **PostgreSQL server dashboard:** sessions you can filter, cancel or terminate; locks; database sizes; and transactions per second and connections as sparklines that refresh while the tab shows.
  - **Preferences > SQL:** the NULL text, date and time format, cell preview length, the data editor's page size, autocomplete, and keyword case for Format.
- **`pm.sql.query(connection, sql, params?)`** in scripts: one read-only statement against a workspace connection, with rows returned as objects (at most 1,000). Read-only is enforced by the database: a read-only transaction on PostgreSQL, a read-only file with `PRAGMA query_only` on SQLite.
- Query tabs ask before closing when they hold unsaved text (**Save** names a new saved query; cancelling the name keeps the tab), and database tabs (queries with their unsaved text, table data, object properties, dashboards) come back when the workspace reopens.
- **Auto-commit** connection setting (Advanced > Behaviour): off, a query tab's run opens a transaction that stays open; the toolbar shows **Transaction open** with **Commit** and **Roll back** whenever the tab is inside one (also after your own `BEGIN`).
- **Run alone** on a result cut short because more statements followed it: the statement runs by itself so **Fetch more** pages through all of its rows.
- **Query plans as a diagram**: data flows from the scans into the result, a card per node with its own time or cost share and actual vs estimated rows, warmer and thicker where the work and rows are, the selected node's details beside it; pan, zoom, fit and arrow keys to walk it. The indented tree is one click away.
- Database actions in the explorer's menu: **New table…** (a template keyed by a database-made UUID), **New schema…**, **New database…**, **Maintenance** (vacuum, analyze, reindex; integrity check and optimize on SQLite), **Back up file…** (SQLite), **Copy connection URL** (never the password) and **Drop database…** (type the name to confirm).
- GUID keys in the data editor: a GUID typed into a SQLite column that keeps GUIDs as 16-byte BLOBs is written as bytes, so it still matches; PostgreSQL `uuid` keys are cast as before. Format SQL can keep keywords as typed (Preferences > SQL > Format keywords as: Keep).
- **Database diagrams (ERD)** for PostgreSQL and SQLite: **Open diagram** on a connection, database or schema in the explorer (or Workspace > Databases), or **New diagram…** for a model without a connection.
  - Tables and views with their columns, keys, nullability and uniqueness; relationships in crow's foot notation (composite and self-referencing too) with orthogonal lines routed around the tables; an automatic layered layout computed off the UI thread; pan, zoom at the pointer, **Fit**, a minimap, **Find a table**, level of detail when zoomed out, schemas to show or hide, colours by schema or per table, and tables collapsed to their keys. Hovering a relationship highlights it and its columns. Hundreds of tables pan and zoom smoothly: only what is in view is drawn.
  - A designer: add, rename and delete tables; edit columns (name, a type list per engine, not null, default, key, unique, identity, comment); draw a foreign key by dragging from a column onto another table's column and set its ON DELETE / ON UPDATE; indexes, checks, notes and areas; multi-select with a marquee, move, align, distribute, snap to the grid, arrow-key nudges, context menus, and undo / redo of every edit.
  - **Uuid key** quick action: PostgreSQL `uuid` with `gen_random_uuid()`; SQLite TEXT (a generated version 4 uuid) or 16-byte BLOB, each with a `CHECK`; foreign keys to it take its type.
  - **Review SQL** compares the design with the database and shows the migration (creates, renames, added, altered and dropped columns, keys, indexes, checks, foreign keys; SQLite tables rebuilt where ALTER TABLE can't do it); **Apply** runs it in one transaction after confirming destructive steps, and rolls back on any error. Model-first diagrams generate the `CREATE` script for either engine. Copy the DDL of selected tables; export PNG or SVG.
  - Diagrams are workspace files (`databases/<name>.erd.json`) synced with git and live collaboration, listed in the explorer with open, rename and delete, and restored with the session.

### Changed

- The response's JSONPath filter parses the body once while the filter bar is open: on a 10 MB body each further query answers in milliseconds instead of about 90 ms.
- Response history is lighter: each recorded response is stored about 40% smaller (JSON bodies are no longer escaped quote by quote), and listing a request's history reads only the start of each entry, so after a send to a request with 25 large responses the list refreshes in about 1 ms instead of 160 ms.
- Large minified responses are prepared for display in one pass: a 10 MB body allocates 20 MB less (a 50 MB one 100 MB less) and its editor document is ready about 10% sooner.
- A failed send, and a response without a body, say so in the Body tab (and what to do next) instead of showing an empty editor; the response bar leaves out time and size when there is no response, and the hint under a failed send wraps instead of running off the edge of a narrow window.
- Times from one second up read in seconds (`1.25 s`) in the response bar, the response history, the console and the collection runner.
- Script autocomplete lists the infrastructure inventory's values as a submenu: one **infra.** entry, then one per item, then its fields (accepting a level opens the next), instead of every `infra.*` name in one long list.
- Object properties leave out the facts the engine doesn't report (SQLite has no owner, sizes or tablespace) instead of blank rows; the connection dialog's body scrolls with **Advanced** open, keeping Save and Cancel in view.

- SQL client speed: PostgreSQL results read about three times faster with a fraction of the memory (100,000 rows: 1.4 s and 6.6 GB allocated before, 0.5 s and 0.18 GB now); sorting fetched rows by a number column is about six times faster; the results grid and the plan diagram lay out each text once instead of on every frame, so scrolling and panning cost far less on the UI thread; copying a large selection is built off the UI thread, and exports stream to the file instead of building it in memory first; typing in a long query does less work per keystroke.
- SQL client empty states say what to do next: the query tab's Results (with the run keys as currently bound), Messages and Plan tabs, the dashboard's sessions (when the filter hides them all) and locks. The dashboard's Locks tab has column headers like Sessions.
- Connection dialog: SSL mode is as wide as the fields beside it, **Read-only** lines up with **Group** under an **Access** label, the SQLite file box's hint fits (the relative-path note is its tooltip), and every field has a name for screen readers. A result cut short because more statements followed now says "Result cut: …".

### Fixed

- Databases: opening a diagram no longer crashes the app when two folders of a connection (such as Tables and Views) are expanded in the explorer.
- SQLite query results took longer the bigger the table: reading which table each result column comes from scanned the whole table (100,000 rows: about 0.3 s per run, on top of the query). Columns now come from the statement itself, and a 100,000-row result reads in a quarter of the time.
- Data editor: a read-only table's notice and a load error showed on top of each other.
- Cancelling a send showed a red **Error** and "The operation was canceled."; it now reads **Cancelled** in a neutral pill, and the sending overlay no longer shows the "Send a request" text through it.
- Screen readers name the request's method box, URL, name and description fields, the body type, the response's header and JSONPath filters, the tests filter and the cookie flags.
- Collection runner: statuses such as "404 Not Found" fit their column at the default window size, and options that wrap to a second row line up on the left. Request **Settings**: number fields keep their height beside a two-line description.
- SQL query results sized their columns before the first rows arrived, cutting text and JSON to the header's width: columns now widen to the first 100 rows (up to about 40 characters, the rest on hover), never shrink one you resized, and a double-click on a header's edge fits the column.
- Variables set by scripts were lost: `pm.globals.set` and `pm.collectionVariables.set` now keep their value for later requests (as local current values, like `pm.environment.set`), `pm.environment.set` works with no environment selected, and **Send with environment** keeps the script's changes to that environment.
- **Explain analyze** failed inside an open transaction; it now rolls back to a savepoint there, keeping the rest of the transaction.

## [0.2.1] - 2026-10-29

Network tools for diagnosing remote hosts: ping, a telnet-style TCP console, TCP and UDP port scans, TLS certificate checks, DNS record lookups, whois and a continuous traceroute (MTR); VLANs tagged by the access point or switch can be recorded, and the LAN scan finds slow and routed devices.

### Added

- **Ping & ports** network tab (**Tools > Network**, and **Ping & ports** on a device in Devices & map): ping with live replies, loss, min/avg/max, jitter and TTL (a count or continuous, interval, size, don't-fragment); a telnet-style TCP connection that shows a service's banner and sends what you type; a port scan of the common ports or any list and ranges (open, closed, no answer); and a TLS certificate check (protocol, cipher, ALPN, subject, issuer, names, chain, expiry and why it isn't trusted). **Check all** runs ping, scan and TLS together. The port scan also does **UDP**: a request each service understands (DNS, NTP, SNMP, NetBIOS, SSDP, mDNS, TFTP, STUN), so answering ports show as open.
- **DNS & route:** **DNS lookup** of A, AAAA, CNAME, MX, NS, TXT, SOA, SRV, CAA and PTR records (or all at once) against this computer's DNS server or any other, repeated over TCP when the answer is too big for UDP; **Whois** for domains and IP addresses (IANA, then the registry and registrar it points to) with registrar, dates, status, name servers, network, organisation and abuse contact picked out; and **Route quality (MTR)**, a traceroute that keeps going with loss, last, average, best and worst time per hop.
- **Devices & map:** the subnet list offers the infrastructure inventory's networks (other VLANs and sites, scanned through the router) and **Local and inventory networks**; a custom target takes several subnets and ranges separated by commas. Devices outside the local subnets get a "routed" segment per /24 on the map.
- **VLANs & segments:** **Set VLAN** records the VLAN id of a segment the computer can't see tagged (Wi-Fi, where the access point tags each SSID, or an access switch port) on that subnet's network in the infrastructure inventory.

### Fixed

- Devices & map missed devices that answer slowly, such as phones and smart-home devices in Wi-Fi power save: addresses that stay silent get a second, longer ping, and the ARP cache is read after it, so late answers count.
- A Wi-Fi network (or a cable on an access port) that is tagged upstream showed as untagged in VLANs & segments and on the map even when the infrastructure inventory had its subnet and VLAN id; it now shows as that VLAN.

## [0.2.0] - 2026-10-29

Developer tools, network tools and an infrastructure inventory: over 70 offline encoding, crypto, security, data and web tools in the app and in scripts (CryptoJS, lodash, moment, uuid, `pm.crypto`, `pm.tools`), network diagnostics with a LAN scanner and an interactive network map, a git-versioned inventory of your hardware, systems and services, a console panel, an optional bring-your-own-key assistant, and Socket.IO, MQTT and SSE requests.

### Added

- **Infrastructure inventory:** document hardware (servers, switches, routers, firewalls, access points, NAS, desktops, laptops, UPS), systems (hosts, hypervisors, VMs, containers), services and networks in the workspace, one YAML file per item under `infrastructure/`, versioned and synced with git; an inventory tab with counts, search and filters, an editor per item, a rack view, a relationship map with pan and zoom, and a validation issues list (unknown references, duplicate IP and MAC addresses, undefined VLANs, rack overlaps, plain-text credentials); services open as HTTP requests and get up/down health checks; `{{infra.<slug>.ip}}`-style variables; YAML import and export, CSV export, and **Import from scan**: the last network scan (or a new one) merged into the hardware by MAC, then IP, with a choice between infrastructure only and all devices; Devices & map adds the devices it shows too.
- **Network tools** (**Tools > Network**, also in the command palette), each a document tab:
  - **Network overview:** every adapter with its addresses and scope badges (APIPA flagged), gateway, DNS, DHCP, MAC, MTU, speed, Wi-Fi SSID and signal, VLAN and VPN product, the default route, filters, copy, auto-refresh and a quick connectivity check.
  - **Connectivity & troubleshoot:** a layered diagnosis in plain words (link, address, gateway, DNS against public resolvers, internet, captive portal, proxy, VPN, IPv6, MTU, latency) with numbered fixes for your OS and copyable commands, then latency, jitter, loss, public IPs and captive-portal detection, with a switch for outside services.
  - **Devices & map:** a LAN scanner (ping and TCP sweep, ARP, reverse DNS, NetBIOS, mDNS and SSDP names and services, open ports, vendors from the MAC, device kinds) with live progress, filters, port checks and CSV/JSON export, and a zoomable, pannable map of the network (internet, the route as an expandable hops pill, routers, segments with device counts, devices coloured by kind with name, address and a response-time dot) whose kind legend filters the map and the list, dims what a search leaves out, scrolls to a device selected in the list, keeps its layout across rescans and exports as PNG. The device list drops the vendor, MAC and port columns when narrow. A default scan covers the networks with a gateway, so host-only virtual switches don't slow it down.
  - **VLANs & segments:** tagged VLANs and untagged, virtual, bridge and VPN segments with their adapters, subnets and devices.
  - **DNS & route:** a DNS benchmark of your servers against public resolvers, and a live traceroute.
- **Developer tools** tab (Tools > Developer tools, Ctrl+Alt+T, and every tool in the command palette): over 70 offline tools that run as you type, with a table of structured results, **Use as input**, copy, pinned favorites and recent inputs (never kept for keys, passwords and tokens). Categories:
  - **Encode:** Base64/Base64URL, URL, HTML entities, hex, Unicode escapes.
  - **Crypto:** MD5/SHA-1/SHA-2/SHA-3 hashes, HMAC, AES-GCM/CBC/CTR/ECB, ChaCha20-Poly1305 and CryptoJS-compatible passphrase encryption, RSA encrypt/decrypt, RSA and ECDSA sign/verify, key pairs, JWT decode/verify/sign, PBKDF2.
  - **Security:** certificate and CSR inspection, a live TLS inspector, self-signed certificates and CSRs, PEM ↔ JWK/JWKS ↔ DER ↔ PKCS#12, TOTP/HOTP, OAuth PKCE, and bcrypt/scrypt/Argon2id/PBKDF2 password hashes.
  - **Data:** JSON format/minify/sort, JSON ↔ YAML/XML/CSV/query string, JSONPath, JSON Schema, types from JSON for eight languages, JSON diff, timestamps.
  - **Text:** a regex tester, text diff, case conversion, line tools, statistics, escaping for nine languages.
  - **Bytes:** gzip/deflate/zlib/brotli, a hex viewer, number bases, a Unicode inspector, data URIs, file types from magic bytes, raw protobuf, MessagePack and CBOR.
  - **Web:** URL parser/builder, query strings, Set-Cookie/Cookie, User-Agent, raw headers explained (Cache-Control, Authorization, CSP, HSTS, CORS, missing security headers).
  - **Network:** DNS (optional DNS-over-HTTPS), TCP port checks, ping, IPv4/IPv6 CIDR calculator.
  - **Reference:** HTTP status codes, headers, MIME types, a CORS explainer.
  - **Generate:** UUID v4/v7, ULID, NanoID, passwords and secrets, cron explainer with next runs, lorem ipsum, fake data.
- A **Tools** button on the toolbar (Developer tools, Assistant and the network tabs). The tools list has a category strip with icons, an icon per tool and a **Network** section, and every tool is in the command palette with its category icon.
- **Tools** and **Network** sidebar panes, as tabs next to Collections and Source Control (also View > Panels). Tools: every developer tool by category, with collapsible headers, counts and a fuzzy search; a click opens it in the Developer tools tab. Network: a live status card (online, this computer's address, adapter and gateway, the public IP once a Network tab has looked it up) with refresh, the Network tabs one click away, and the devices of the last scan by kind; a click on a device opens Devices & map with it selected, and **Scan the network** starts a scan when there is none. The sidebar's tab strip shows icons, with the selected pane's title. The Tools pane starts with the pinned and recently used tools; the Network pane colours device kinds like the map, and unnamed devices show what they are instead of their address twice.
- Smart input: a pasted JWT, Base64, timestamp, certificate, key, `otpauth://` URI, data URI, gzip payload, URL, JSON, YAML or XML is recognized and the matching tools are offered. **Open in Developer tools** on any code editor's selection opens it on the right tool.
- Tool **recipes**: chain tools (for example Base64 decode → decompress → format JSON) with each step's output, time and error shown, recomputed as you type; recipes can be saved.
- Scripts: `pm.tools` runs the offline developer tools (`pm.tools.run(id, input, options)`, `result`, `list`, and `totp`, `base64`, `gzip`, `gunzip`, `timestamp` shortcuts).
- `{{$totp secret}}` dynamic variable: the current TOTP code for a base32 secret or an `otpauth://` URI.
- **Workspaces home** (Workspace > All workspaces, the toolbar's workspace menu, or **All workspaces** on a workspace's home): every workspace you've opened as a card with its name, folder, collection, request and environment counts, when it last changed, and open and shared badges, with search. A card opens the workspace on its collections home; right-click to show the folder or remove it from the list. Esc goes back. The start page is the same view, and up to 100 workspaces are remembered (the recent menu still shows 10).
- **Console panel** (View > Panels > Console): every request of the session in order, sent from tabs, the collection runner or `pm.sendRequest`, with method, URL, status, time and the request it came from. Rows expand to the headers and bodies as sent and received, and script logs, failed tests, errors and unresolved-variable warnings sit in between. Toggles filter network, logs, warnings and errors; search covers URLs, headers and bodies; timestamps can be turned off; entries can be copied; the newest entry stays in view.
- Hints for failed and suspicious sends, in the response pane and the console: nothing listening on the port, unknown hosts, untrusted or mismatched certificates, timeouts, resets, proxies, `{{variables}}` left unresolved, 401/403/404/405/415/429/5xx with what to check, and HTML returned where JSON was asked for. TLS errors now name the cause (for example `UntrustedRoot`) instead of "see inner exception".
- **Generate tests from this response** (response **More actions**): a new post-response step checking the status, a response-time budget, the content type and the JSON body's shape, all offline.
- JSON tree **Save as variable…**: a post-response line keeps the value in the active environment (set right away too) or a collection variable on every send; **Add test for this value** adds a test for it.
- **Assistant** tab (Tools > Assistant, off until set up): write tests from a response, explain a response or error, write a pre-request script, create a request from a description, or chat, using a model you choose: any OpenAI-compatible server (OpenAI, Ollama, LM Studio, OpenRouter, gateways) or the Anthropic API. Generated scripts become new script steps and generated requests new requests. Replies stream in and can be stopped. Secrets in headers, query, auth, cookies and bodies are masked, `{{variables}}` are never resolved, scripts are never sent, and bodies are cut to 16 KB. The API key is kept in the OS keyring (DPAPI on Windows).
- **Socket.IO requests:** connect to Socket.IO v2, v3 and v4 servers over WebSocket with the usual params, headers, auth, cookies and variables; join a namespace with an optional JSON auth payload; emit events with JSON or text arguments, with or without an ack; watch sent and received events and acks in a live, filterable log with pretty-printed JSON; choose which events to show with listeners; optional reconnect with exponential backoff.
- **MQTT requests:** connect to a broker over `mqtt://`, `mqtts://`, `ws://` or `wss://` (MQTT 3.1.1 or 5, client ID, clean start, keep-alive, last will, Basic auth credentials, certificate and proxy settings), manage subscriptions while connected, publish with QoS, retain and MQTT 5 content type and user properties, and watch messages live in a filterable log with direction, topic, QoS and retain badges, pretty-printed JSON or hex payloads and MQTT 5 properties; optional automatic reconnect with exponential backoff that subscribes again.
- **Server-sent events (SSE) requests:** connect to a `text/event-stream` endpoint (GET, or POST with a body, with the usual headers, auth and variables) and watch events arrive live in a filterable list with time, type, ID and pretty-printed JSON data; copy and clear; optional automatic reconnect that honours the server's `retry` delay and resumes with `Last-Event-ID`.
- MIT license for the whole project (desktop app, Core library and collaboration server), and third-party notices for every bundled component, shown from **Help > About > Licenses**.
- Scripts: more of Postman's `pm.request`: `pm.request.url` is a URL object with `query` (get, has, add, upsert, remove, each, toObject), `update()` and `getQueryString()`; the body exposes `urlencoded`, `formdata`, `graphql` and `update()`; `pm.request.auth` reads and sets the type and parameters of basic, bearer, API key and the other auth types.
- Scripts: `pm.sendRequest` accepts Postman's body shapes (raw, urlencoded, formdata, graphql), an `auth` and a per-call `timeout`, and returns a promise when called without a callback.
- Scripts: post-response scripts can change the response with `pm.response.setBody`, `pm.response.setStatus` and `pm.response.headers` (add, upsert, remove); later steps see the change and the response as received is kept.
- Scripts: `CryptoJS` (global and `require('crypto-js')`), compatible with crypto-js output: WordArray, Hex/Base64/Base64url/Utf8/Latin1/Utf16 encoders, MD5 and SHA-1/256/384/512, HMAC, PBKDF2, and AES with a passphrase (OpenSSL format) or a key and IV in CBC, ECB or CTR mode.
- Scripts: `require` for `crypto-js`, `lodash` (also the `_` global), `moment`, `uuid`, `atob` and `btoa`, as built-in subsets that load on first use; other names fail with the list of available ones.
- Scripts: `pm.crypto` for hashes (including SHA-3), HMAC, AES-GCM, RSA encryption and signatures (OAEP, PKCS#1 v1.5, PSS), ECDSA, JWT sign/decode/verify (HS, RS, PS and ES algorithms) and random bytes and UUIDs.
- Script editor completion for `CryptoJS`, `_`, `require` and `pm.crypto`.
- Scripts: `pm.visualizer.set(template, data)` renders a Handlebars-style template (`{{value}}`, `{{{html}}}`, `#each`, `#if`/`else`, `#unless`, `#with`) to HTML; `pm.visualizer.clear()` removes it.
- Each send records the request as sent: method, final headers (auth, cookies, content headers included) and the body text up to 64 KB, with secret prompt answers masked.
- HTML preview loads the page's linked stylesheets (and their `@import`s, one level), with the same isolated client and size, count and time limits as images; `file:` is never loaded.
- HTML preview zoom: buttons with a percentage readout, Ctrl+mouse wheel, and Ctrl+= / Ctrl+- / Ctrl+0 while the page has focus.
- HTML preview right-click menu: **Copy**, **Reload images and styles**, **Reset zoom**.
- **Visualize** body view (Ctrl+Alt+5) for HTML set by `pm.visualizer.set`, opened automatically when a script produces one.
- **Transformed by script** badge when a post-response script changed the response, with a toggle to view the original status, headers and body.
- **Request** response section showing what was actually sent: method and URL, headers, and the text body.
- Scripts can upload files, as in Postman: file parts in `pm.sendRequest` form data (`{ key, type: 'file', src }`) and file bodies (`{ mode: 'file', file: { src } }`); `pm.request.body.formdata` can add file parts and re-point them, and `pm.request.body.file` sets a file body. Relative paths resolve against the workspace folder. Files outside it need the new **Allow files outside the workspace** setting (Preferences > Scripting, off by default). `.postfree`, `.git` and the app data folder are never readable, links are followed before checking, and monitors on the server can't use files.
- **Sample requests** (**Help > Add sample requests**, or the button on an empty workspace home): a ready-to-send collection covering methods and bodies, auth, response types, chained requests, request and response transforms, the visualizer, `pm.sendRequest` and GraphQL.

### Changed

- The HTML preview keeps its scroll position when the page is laid out again (images or stylesheets arriving, a resize); a new response still starts at the top.
- The server's Docker image no longer includes the EF Core design-time tools and the C# compiler they pull in.
- SSE auto-reconnect backs off: each failed attempt doubles the wait (from the server's `retry` delay, up to 60 s, with random jitter), the count starts again once a reconnect opens the stream, and the event list says when the next attempt is due ("Reconnecting in 12 s (attempt 4)…").
- Scripts: `pm.request.body.mode` uses Postman's names `urlencoded` and `file` (was `formurlencoded` and `binary`; the old names are still accepted when assigned).
- Scripts: `pm.request` and `pm.response` are prepared only when a script uses them, so scripts that only work with variables or tests run faster. A leftover raw text no longer switches a body without a mode to raw when a script reads the request.
- Documentation site restyled: a landing page with feature and guide cards, brand colours in light and dark themes, a clearer sidebar with the current page highlighted, previous/next cards, a GitHub link in the header and a license footer.

### Fixed

- Server-hosted monitors no longer send a request's file body or file form parts: those paths name files on the server, so the request now fails with a clear error instead of uploading them.

## [0.1.0] - 2026-10-28

The first release: a fast, offline-first API client for Windows, macOS and Linux, with an optional self-hosted collaboration server. A workspace is a plain git repo of JSON files. No account, no cloud, no lock-in.

### Added

- **Requests:** HTTP, GraphQL, WebSocket and gRPC; every common body type; Basic, Bearer, API key, Digest, NTLM and OAuth 2.0 auth; `{{variables}}` from globals, collections, environments and data files; cookie jar; code snippets (cURL, C#, JavaScript, Python, HTTPie).
- **Responses:** Pretty, Raw, Tree and Preview (HTML, PDF) views, a JSONPath filter, response history and side-by-side compare.
- **Examples:** an editable body with Tree, Headers and Schema tabs. Per-status JSON response schemas can be inferred from an example, and every example is checked against its schema.
- **Scripting and testing:** Postman-style `pm.*` pre-request and test scripts, a collection runner with iterations and data files, a local mock server (bodies fill `{{request.*}}` placeholders), and monitors.
- **Git built in:** Source Control pane, history graph, readable per-field diffs, branches, merge, stashes, tags, cherry-pick, revert and pull requests.
- **Import / export:** import Postman, Insomnia, OpenAPI and cURL; export any selection as Postman, OpenAPI, Insomnia, HAR, an HTTP file or a cURL script.
- **Collaboration server (optional, Docker):** shared workspaces with Viewer / Editor / Owner roles, invites, realtime presence, hosted mocks and server-side monitors.
- **MCP server (off by default):** local MCP clients can list, create and send the open workspace's requests.
- Self-contained packages for Windows (installer and portable exe), macOS (Apple Silicon `.dmg` / `.zip`) and Linux (AppImage and tarball).

[Unreleased]: https://github.com/almesalati/PostFree/compare/v0.9.0...HEAD
[0.9.0]: https://github.com/almesalati/PostFree/compare/v0.8.0...v0.9.0
[0.8.0]: https://github.com/almesalati/PostFree/compare/v0.7.0...v0.8.0
[0.7.0]: https://github.com/almesalati/PostFree/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/almesalati/PostFree/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/almesalati/PostFree/compare/v0.3.0...v0.5.0
[0.4.0]: https://github.com/almesalati/PostFree/commit/718331e
[0.3.1]: https://github.com/almesalati/PostFree/commit/fde8eed
[0.3.0]: https://github.com/almesalati/PostFree/compare/v0.2.1...v0.3.0
[0.2.1]: https://github.com/almesalati/PostFree/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/almesalati/PostFree/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/almesalati/PostFree/releases/tag/v0.1.0
