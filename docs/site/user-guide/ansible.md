# Ansible

PostFree builds Ansible playbooks, inventories and roles from forms, so you don't have to write YAML. What it saves is plain Ansible: the workspace's `ansible/` folder holds ordinary playbooks, YAML inventories and roles that run with `ansible-playbook` as they are, diff cleanly in git and are shared with teammates like requests. You can also run a playbook from the app and read the results per host.

## The Ansible pane

Open it from the sidebar's **Ansible** tab (`Ctrl+Alt+A`), or **Workspace > Ansible**. It lists the project in three sections:

| Section | Files |
| --- | --- |
| Playbooks | `ansible/*.yml` (except `requirements.yml` and `galaxy.yml`), and playbooks in folders below it (`ansible/web/deploy.yml`) |
| Inventories | `ansible/inventory/*.yml` |
| Roles | `ansible/roles/<name>/` |

| Action | How |
| --- | --- |
| New playbook, inventory or role | The buttons at the top, or right-click. A playbook goes into the folder you right-clicked; a name with slashes (`web/deploy`) files it in folders made as needed. |
| Playbook folders | Right-click > **New playbook folder…** (or **New folder here…** on a folder). Drag a playbook or folder onto a folder, a playbook in it, or **Playbooks** (the top), or use **Move to**; Ctrl+click or Shift+click selects several to move together. Renaming or deleting a folder takes what is in it; open tabs follow. Folders named like Ansible's own (`roles`, `group_vars`, `tasks`…) aren't playbook folders. Runs find `roles/` from any folder; `group_vars/` beside a playbook only loads for playbooks in that folder (Ansible's rule), so keep shared ones next to the inventory. |
| Import | The import button: pick YAML files; playbooks are copied into `ansible/`, inventories into `ansible/inventory/`, unchanged. |
| Open | Double-click or `Enter`. |
| Rename | `F2` or right-click > **Rename…**. Open tabs follow the file (or the folder). Renaming a role doesn't rename it in the plays that use it. |
| Delete | `Delete` or right-click > **Delete…** (a role goes with everything in it). |
| Add a role to a playbook | Drag the role onto the playbook: it joins the playbook's first play. |
| Run | Right-click a playbook > **Run…**, or the run button. |
| Export | Right-click a playbook > **Export as zip…** |
| Add samples | **Add samples** in the empty pane, right-click > **Add samples**, or **Workspace > Ansible > Add samples**. |

### Samples

**Add samples** adds a small project to learn from and copy: files already in `ansible/` with the same name are left alone.

| File | What it shows |
| --- | --- |
| `hello.yml` | Facts and `debug`: is every host reachable, and what is it? |
| `system-report.yml` | Registered command output, `changed_when: false`, a multi-line message. |
| `demo-site.yml` | A role in a play, play vars, tags. |
| `roles/demo` | Tasks with `file`, `template`, `lineinfile`, `copy` and a loop, a condition, a handler, defaults and a template. Everything goes under `/tmp/postfree-demo`, so no root is needed, and a second run changes nothing. |
| `inventory/local.yml` | This computer, with `ansible_connection: local`. |
| `inventory/docker-lab.yml` | The two servers of `docker/sshd` in the PostFree repository. |

To run them on Windows without WSL, start the lab (`pwsh docker/sshd/keys.ps1`, then `docker compose -f docker/sshd/compose.yaml up -d --build`), add a host for `127.0.0.1:2222` (user `dev`, password `dev`), and pick it as the control host in the run tab: it has `ansible-core`, and reaches the second server, `internal`, with a key of its own.

## Building a playbook

A playbook tab has three columns: the **plays**, the selected play, and the **YAML** with the problems found.

**Plays.** Add, delete and reorder them with the buttons above the list. A line that imports another playbook (`import_playbook`) shows what it imports.

**Play settings.** Name, **hosts** (a pattern: `all`, `webservers`, `web1:web2`), become and become user, gather facts, the play's **variables**, **vars files** (one per line) and **roles** (type a role's name or pick one of the workspace's).

A variable's value is YAML as you would type it: `8080` is a number, `"8080"` a string, `true` a boolean, `[nginx, git]` a list, and several lines a list, a mapping or a block of text. Values read from a file keep their quoting.

**Task lists.** The tabs under the settings switch between **Pre-tasks**, **Tasks**, **Post-tasks** and **Handlers**.

| Action | How |
| --- | --- |
| Add a task | **Add task** (or `Insert`): search the module catalog (`copy`, `apt`, `service`, `docker`…) and press `Enter` for the first match. A name that isn't in the catalog becomes a custom module. |
| Add a block | The block button: tasks that share keywords, with **rescue** (runs when one of them fails) and **always** parts, added with the buttons next to it while the block is selected. |
| Reorder | Drag a task onto another one to move it before that one, onto a block's part header to move it into the block; or `Alt+Up` / `Alt+Down`. |
| Duplicate | `Ctrl+D` or the copy button. |
| Delete | `Delete` or the delete button. |

A task with errors has a red mark, one with warnings a yellow one.

**The task form.** Selecting a task shows its form, made from the module's schema:

- Each parameter has the input its type wants: text, a list of choices or true/false, or a box for lists (one item per line), mappings (`name: value` per line) and long text. Required parameters are marked `*`, and a missing or ill-typed value is shown under its field ("Required", "Expects a whole number").
- In a text field, typing `{{` offers the variables the play knows: its vars, registered results, its roles' defaults and vars, the inventories' variables, and common facts. Picking one closes the expression.
- Arguments the catalog doesn't list (and all of a custom module's) are name / value rows under **Other arguments**.
- **Advanced** holds the keywords: **when** (one condition per line, all must hold), **loop** (a list or `{{ variable }}`), **register**, **notify** (handler names, completed from the play's handlers), **tags**, **become** and become user, **delegate to**, **ignore errors**, **changed when** and **failed when**; handlers also have **listen**.

A task written the short way in a file (`command: ls -l`, `apt: name=nginx`) keeps that form; its command or free-form text is the form's first field.

### The YAML and Edit YAML

The right column shows the YAML the builder writes, live, with highlighting. To change something the forms don't cover, turn on **Edit YAML** (the pen): the text becomes editable, and applying it (the check button, or turning Edit YAML off) parses it back into the builder. If it doesn't parse, the editor stays open with the error.

### Problems

Under the YAML, the problems found as you edit:

- errors: a play without hosts, a task without a module, a missing required argument, a value of the wrong type;
- warnings: a module that isn't in the catalog (its arguments aren't checked), an argument the module doesn't have, a `notify` no handler answers, a role that isn't in `ansible/roles`, and a variable nothing defines (in the play, its roles, an inventory, a registered result, `set_fact`, a loop). A variable tested with `is defined` or given a `default(...)` isn't flagged.

Click a problem to go to its task.

## Inventories

An inventory tab shows the **groups** as a tree under `all`; select one to edit its name, **variables** and **hosts**, and select a host to edit its variables (`ansible_host`, `ansible_user`, `ansible_port`…). The add buttons add a child group to the selected one, or a host to it.

**Import hosts** asks where from. **Infrastructure inventory** adds the systems and hardware of the workspace's [infrastructure inventory](infrastructure.md) that have an IP address, each with `ansible_host`: into the selected group, or, when `all` is selected, into groups by kind (`vms`, `linux_hosts`, `servers`, `switches`…) and by tag. **Remote hosts** adds the saved SSH hosts (see below). Hosts already there are kept.

### The saved hosts as an inventory

Each host of the [Remote hosts](remote-hosts.md) pane with SSH becomes an inventory host (its name lower-cased, spaces as `-`) in a group per folder (every level), per label and for its environment (`Production/Web Servers` → `production` and `web_servers`). It gets `ansible_host` (the address, `{{variables}}` resolved), `ansible_port` (when not 22), `ansible_user`, `ansible_ssh_private_key_file` (a key file; `~/` stays as written, so it is the control node's home folder), and behind jump hosts `ansible_ssh_common_args: -o ProxyJump=user@bastion:port,…`. Passwords are never written: hosts that sign in with a password need a key for Ansible. Hosts with remote desktop only aren't included.

## Roles

A role tab has **Tasks** and **Handlers** (the same builder as a play's), **Defaults** (`defaults/main.yml`, the lowest precedence) and **Vars** (`vars/main.yml`), and **Templates and files**: add, edit and delete the files under `templates/` (for the `template` module's `src`) and `files/` (for `copy`). Save writes every part that has content.

## Running a playbook

**Run** (in a playbook tab, the pane, or `Ctrl+Shift+F5`) opens a run tab. Saving open Ansible tabs first is automatic.

| Option | Meaning |
| --- | --- |
| Run on | **This computer** (macOS, Linux; on Windows only an Ansible on `PATH` with a POSIX `sh`), a **WSL** distro (on Windows), or a **Control host over SSH**: any saved SSH host with Ansible installed, picked under **Control host** (remembered per workspace). The tab checks that `ansible-playbook` is there and shows its version, or how to install it. |
| Playbook, inventory | Any of the workspace's, or **Saved hosts (Remote hosts)**: an inventory generated from the saved hosts for this run (no file is written). |
| Limit, only tags, skip tags | `--limit`, `--tags`, `--skip-tags`. |
| Extra vars | A YAML or JSON mapping, or `name=value` lines. |
| Check mode | `--check --diff`: shows what would change without changing it. |
| Verbosity | `-v` to `-vvvv`. |
| Become and vault passwords | Asked for only if set. **Remember the passwords on this computer** keeps them in the workspace's local state (`.postfree/`, protected by the OS keyring), never in its files. |

The passwords and extra vars never appear on a command line: the run receives them on its standard input and writes them to files in a private temporary folder (readable only by you, removed when the run ends) that `ansible-playbook` reads with `-e @file` and `--vault-password-file`. The command shown under the button is what runs, with placeholders for those files.

On a control host over SSH, each run makes a private temporary folder there (mode 0700), copies the workspace's `ansible/` folder into it over SFTP, runs the same script over the SSH connection (passwords, extra vars and the generated inventory on its standard input, as above), and removes the folder afterwards, also when the run fails or is cancelled. **Cancel** stops the run's process group there. `~/.local/bin` is added to `PATH`, so a `pipx` install is found. The hosts in the inventory are reached from the control host, so its own SSH keys and `known_hosts` apply.

**Run playbook on these hosts…** in the Remote hosts pane (a multi-selection) opens a run tab on **Saved hosts** with `--limit` set to the selected hosts.

On WSL the workspace is reached through `/mnt/<drive>/…` (a workspace inside the distro, `\\wsl$\<distro>\…`, works too). Ansible ignores an `ansible.cfg` in a folder every user can write to, which is what Windows drives look like from WSL; PostFree sets the roles path itself, so roles are found anyway.

**Output.** **Log** streams the plain output. **Results** shows each task's outcome per host (ok, changed, failed, unreachable, skipped, failed but ignored; hover for the error message) and the **PLAY RECAP**. **Cancel** stops the run on the control node and then the process.

## Export

**Export** writes a zip that runs anywhere with plain `ansible-playbook`: the playbook and the playbooks it imports, the roles it uses (by name, or through `include_role` / `import_role`), the inventories, its vars files and included task files, the `group_vars/`, `host_vars/`, `files/`, `templates/` and `library/` folders, and an `ansible.cfg` that points at the roles and the first inventory (the project's own `ansible.cfg` when it has one).

## On disk

See [Workspace format](../workspace-format/files.md#ansible). The builder writes YAML the way Ansible's docs do: `---` first, two-space indents, lists indented under their key, long strings on one line, multi-line text as `|` blocks, and Jinja strings in double quotes. Keys the builder doesn't know are kept, in their place. The comment block at the top of a file is kept; comments inside it, anchors and aliases are not (an alias is written out in full).

Only YAML inventories are edited; an INI inventory, and `group_vars/` / `host_vars/` folders, are still used by `ansible-playbook` but not shown.
