# Variables and environments

Variables let one request work against several servers and accounts. Write `{{name}}` anywhere a request accepts text, and PostFree replaces it with the variable's value when the request is sent.

## Syntax

| Form | Meaning |
|---|---|
| `{{name}}` | The value of the variable `name`. Spaces just inside the braces are ignored (`{{ name }}`). Names can't contain spaces or braces. |
| `{{$name}}`, `{{$name arg …}}` | A dynamic variable, generated fresh for every occurrence, such as `{{$guid}}` or `{{$randomInt 1 10}}`. See [Dynamic variables](dynamic-variables.md). |
| `{{$prompt "Label"}}` | A value asked when the request is sent. See [Dynamic variables](dynamic-variables.md#prompt). |

Rules:

- A name that isn't defined in any scope is left in the text as written, braces included.
- A variable's value may itself contain `{{other}}` variables; they are resolved too, up to 10 levels deep. A variable that refers to itself stops resolving instead of looping.
- Disabled variables (unchecked rows) are ignored.

Variables are resolved in the URL, query params, header names and values, every body type (text, form keys and values, file paths, the content type override), every auth field, WebSocket subprotocols and messages, and gRPC addresses, service and method names, messages, metadata and `.proto` paths.

## Scopes and precedence

A name can be defined in several scopes. The narrowest scope wins:

| Priority | Scope | Defined in | Shared through git |
|---|---|---|---|
| 1 (highest) | **Local** | Scripts, with `pf.variables.set`, for the current send only. | No |
| 2 | **Data** | The current row of a collection runner data file. | No |
| 3 | **Environment** | The active environment: its current value if one is set on this machine, else its initial value. | Initial values only |
| 4 | **Collection** | The **Variables** tab of the request's collection. | Yes |
| 5 (lowest) | **Globals** | **Globals** in the Variables tab. | Yes |

Hovering a variable shows which scope its value comes from (see [Variables in editors](#variables-in-editors)). For the script API, see [pf API reference](pf-api.md); for data files, see [Collection runner](collection-runner.md).

## Collection variables

Open a collection's settings (Enter on the collection, or click the collection picker's name in the sidebar) and use the **Variables** tab. Folders don't have variables. Collection variables are saved with the collection and apply to every request in it. Save with Ctrl+S. The search bar above the grid works as in the Variables tab (see [Searching and editing variables](#searching-and-editing-variables)).

## Globals

Globals apply to every request in the workspace. Pick **Globals** in the [Variables tab](#the-variables-tab) and save with Ctrl+S. They are stored in `workspace.json` and shared with everyone who has the workspace, so keep secrets in an environment instead.

## Environments

An environment is a named set of variables, such as `baseUrl` and `token`, stored as its own file in the workspace's `environments/` folder. Only one environment is active at a time; with **No environment** selected, only the other scopes apply.

The sidebar's ENVIRONMENTS section lists only the environments that apply to the collection selected above: the ones locked to it and the shared ones. **+** locks a new environment to that collection. The **Show the environments of all collections** button lists every environment; it is off by default, applies to the [Variables tab](#the-variables-tab) too, and is kept on this computer. With all collections shown in the sidebar, every environment is listed as well.

Environments can be grouped in folders (`staging`, `regions/eu`), which the sidebar's ENVIRONMENTS section shows as rows you open and close. The environment pickers (the toolbar, **Switch environment…**, monitors and export) show an environment with its folder: `regions / eu / Frankfurt`.

### Creating and managing environments

| Action | How |
|---|---|
| Create | The **+** button in the sidebar's ENVIRONMENTS section, **File > New > Environment**, the sidebar's **New…** > **Environment**, or **+** in the Variables tab. New environments are named "New Environment". |
| Edit | Click the environment in the sidebar, choose **Edit** in its context menu, or open **Workspace > Variables and environments**. |
| Rename | **Rename** (F2) in the sidebar, or the name box in the Variables tab. |
| Duplicate | **Duplicate** in the sidebar's context menu creates "<name> Copy" with the same variables and your current values. |
| Delete | **Delete** in the sidebar, or in its menu in the Variables tab. Both ask first; deleting also removes the environment's local current values. |
| File in a folder | **Move to** in the sidebar's context menu: the top level, an existing folder, or **New folder…** (a path such as `regions/eu`), or drag environments onto a folder (or an environment in it; empty space for the top level). Moving moves the file; a folder left empty goes. Ctrl+click or Shift+click selects several to move together. |
| Manage a folder | Right-click the folder: **New environment here**, **Shared variables…**, **Rename folder…** (its subfolders and shared variables follow) and **Ungroup** (its environments move up one level). Click or `Enter` opens and closes it. |
| Lock to a collection | Right-click an environment > **Lock to collection** > a collection (or **All collections**), or pick it under **Applies to** next to the name in the Variables tab. A locked environment applies only to that collection's requests: the pickers offer it only there, a request of another collection never resolves its values (a collection run or monitor of another collection runs without it), and opening another collection's request moves away from it, to the collection's default environment, else the first one locked to that collection, else **No environment**. The lock is stored in the environment file, so the whole workspace shares it; a lock icon marks locked environments in the sidebar and the toolbar picker. |
| Default for a collection | Right-click a collection > **Default environment** > an environment (or **None**). Opening or switching to one of its requests then makes that environment active, and the status bar says so. It's your choice, kept on this computer, not in the workspace. |
| Compare two | **Compare with…** in an environment's context menu: every variable of the two side by side, as requests resolve it (folder variables, its own, your current values), secrets masked. **Differences only** (on at first) hides the ones that match; pick other environments at the top. |
| Share variables in a folder | **Shared variables…** on a folder: one `key: value` per line (`//` in front turns one off). Every environment in the folder, and in its subfolders, has them unless it sets its own; an inner folder's value wins over an outer one's. They are plain shared values in the workspace (`environments/<folder>/folder.vars.json`): keep secrets in an environment. **Ungroup** copies a shared value into each environment that used it, so nothing resolves differently, and an exported environment includes the values it inherits. |

![The Variables tab: globals, environments and collections, and the variables of the selected environment, with initial and current values](../images/user-guide/variables-environment.png)

### Check variables

**Workspace > Check variables…** lists, with the environment you pick (the active one at first):

- **Missing**: `{{names}}` that requests, folders or collections use but nothing defines for them: not the globals or the inventory, not their collection's variables, not the environment (its folder's shared variables and your current values included). Each shows where it is used; double-click one to open the first. A name a script mentions in quotes (`pf.environment.set("token", …)`) is marked *a script may set it*. Dynamic variables (`{{$guid}}`) and prompts never count as missing.
- **Unused**: the environment's own variables, the globals and each collection's variables that nothing refers to: no `{{name}}` in a request, folder or collection (a collection's variable: in that collection), no script mentioning it in quotes, no other variable's value, database connection, broker, host or snippet using it.

**Check again** re-reads after you change things.

### The Variables tab

**Workspace > Variables and environments**, or the gear in the sidebar's ENVIRONMENTS section, opens the Variables tab. The list on the left has what holds variables for the collection selected in the sidebar:

- **Globals**.
- **Environments**, by the collection they're locked to (those for all collections last), then by folder and name. The circle makes one active, as in the sidebar.
- **Collections**, with the collection's variables. **Variables** in a collection's right-click menu goes straight there. The collection's own page edits the same variables.

The button next to **Find** shows the variables of all collections. It is off by default and is the same setting as the sidebar's. When you select another collection, the list and the editor follow. A row with unsaved changes stays listed, and so does one you opened from elsewhere while it is in the editor.

Each row shows its number of variables, and a dot while it has unsaved changes. **Find** above the list looks for a name, collection, folder or variable: type `token` to see everything listed that defines it. **+** creates an environment, locked to the collection in the editor, else to the one selected in the sidebar (with everything shown, the one of the request or folder tab you last opened), and puts the cursor in its name.

The editor on the right shows the picked row. For an environment that includes its name, the collection it's locked to and **Set active**. The **More actions** button (or a right-click on the row) has **Duplicate** (a copy of what the tab shows, unsaved edits, current values and collection lock included), **Lock to collection**, **Folder's shared variables…**, **Pin to top**, **Compare with…**, **Discard changes** (this environment only) and **Delete**. The variable search stays while you switch rows.

The variables grid has these columns:

| Column | Meaning |
|---|---|
| checkbox | Enabled. Disabled variables are ignored. |
| **Variable** | The name. |
| **Initial value** | Saved in the environment file and shared with the workspace. |
| **Current value** | Stays on this machine and overrides the initial value. While it is empty, the initial value shows dimmed. |
| lock toggle | Secret: the values are masked and never written to the shared file. |

Creating and deleting environments take effect at once. Names, collection locks and variables are saved with Ctrl+S or **Save**, which writes only what you edited.

If a value you are editing is changed elsewhere before you save (by a teammate's sync, or from a request), your edit stays and the row and its set show a warning sign. Its tip shows the other value: click the sign to use that one, or save to keep yours.

### Searching and editing variables

The environment, globals and collection variable editors share these tools:

- **Search** (Ctrl+F, Esc clears): shows the rows whose name or value contains the text, in any case; in an environment the current value counts too. A secret matches only by its name. The matches are highlighted, and the count of matching rows shows beside it.
- **Replace** (Ctrl+H, or the button beside the search): type the replacement and press Enter or **Replace all**. It replaces the search text, in any case, in the values of the rows shown (initial and current values), and in names too with **Names too**. Secret values are left alone. Nothing is saved until Ctrl+S.
- **Up / Down** in a cell move to the same cell of the row above or below.
- Right-click a row for **Copy as {{name}}**, **Duplicate row**, **Sort by name** and the other row actions. In an environment, **Current values** > **Persist** copies a current value into the initial value (secrets excepted) and **Reset** clears it, for one row or all.

### Rename everywhere

Right-click a variable in an environment, the globals or a collection's variables and choose **Rename everywhere…**. Type the new name, and PostFree changes, in the saved files:

- the variable itself, in every environment, environment folder, collection and the globals that define it (your current values follow);
- every `{{name}}` in requests, folders and collections (URL, params, path variables, headers, bodies, auth, examples) and in other variables' values;
- scripts that read or write it by name: `pf.environment.get("name")`, `pf.collectionVariables.set('name', …)`, `pf.globals.unset(…)` and the like (`pm.` too).

Save or discard the tabs with unsaved edits first; the rename is refused while there are any. The status bar says how many files changed, and the workspace's history (git) has the change if you want it back. A name a script builds at run time, the script library and the database, broker, host and Proxmox files are not changed.

### .env files

**Paste rows** in a variable grid reads a `.env` file from the clipboard: `KEY=value` lines (`export` in front allowed), values bare, in single quotes or in double quotes (with `\n` and `\"`), `#` comments. In an environment, the globals or a collection's variables, a name the grid already has gets the new value instead of a second row. **Copy rows > All as .env** copies the enabled rows as a `.env` file; in an environment it copies what requests use (the current value when set, secrets included, so mind where you paste it).

### Choosing the active environment

- The environment picker in the toolbar. It lists the environments that apply to the collection of the request or folder tab you last opened: the ones locked to it first, then the shared ones.
- The environment item in the status bar, or Ctrl+E (**Workspace > Switch environment…**), which opens the palette's environment list.
- The circle before an environment's name in the sidebar (click the check mark of the active one to deactivate it).

Each collection keeps its own active environment: the one you pick while working in a collection's requests comes back when you open one of its requests again, so picking an environment for one collection doesn't change another's. A collection's default environment, when set, wins over the last pick. These choices are remembered per workspace on this machine (in `.postfree/state.json`), so teammates can use different environments without affecting each other.

### Setting a value where you use it

- **The peek** button (the eye next to the toolbar's environment picker) lists the active environment's enabled variables with their effective values (the current value when set, else the initial value), secrets masked. Search them by name or value, and change a value right there: Enter, leaving the box or closing the list keeps it, Esc drops it. An edit is a *current value*: it is used on this computer only, and emptying it goes back to the initial value. **Edit** opens the environment in the Variables tab.
- **Right-click a `{{variable}}`** in the URL, a header, the body or any other field and choose **Set name…**. In an environment this too sets the current value; a collection variable or a global is saved for everyone. For a name nothing defines, **Add name…** adds it to the active environment, or to the globals without one.

**Send with environment** in the menu next to **Send** sends a request once with another environment. See [HTTP requests](http-requests.md#sending).

## Initial and current values

Each environment variable has two values:

- The **initial value** is part of the environment file, committed to git and shared with the workspace.
- The **current value** is yours. It lives only in `.postfree/state.json` on this machine and, when set, overrides the initial value.

An empty current value means "use the initial value". When a script changes an environment variable during a send (`pf.environment.set`), the new value is stored as the variable's current value, and a variable a script removes loses its current value. A variable that a script creates but the environment doesn't define appears in the editor as a row with only a current value.

With **Scripts update initial values** on (Preferences > Scripting), a script's pf.environment.set also writes the variable's initial value in the shared environment file, which is committed and synced, and adds the variable when the environment doesn't define it. Secret variables are never written there. `unset` and `clear` still change only current values.

With unsaved edits in the Variables tab, a script's changes still appear in the rows you haven't edited, and saving the tab keeps them. Rows you edited keep your edits.

Script changes to globals, collection variables and local variables only last for that send.

## Extract and set as variable

- **Extract to variable…**: select text in the URL, a key-value cell, an auth field or a request body, right-click and choose it. Give the variable a name and choose where it goes: **Environment** (the one the request resolves with), **Collection** (the request's) or **Globals**. The selected text becomes its value and is replaced by `{{name}}`. A URL is offered the name `baseUrl`.
- **Set as variable…**: the same from text selected in a response (a token, an id), without changing the response.

In an environment the value becomes the variable's initial value and your current value for it is cleared, so the new value is the one that applies. **Secret** (offered for environments, and ticked when the name looks like a password, token or key, or the value like a bearer token or JWT) keeps the value on this computer only. An editor of that scope with unsaved edits gets the row too, so saving it keeps the variable.

## Secrets

Toggle the lock on a variable row to make it a secret:

- Its values are masked in the grid (shown while you edit the cell) and in tooltips, the peek list and variable hovers.
- Its initial value is never written to the shared environment file. When you save, a value typed into the initial value of a secret is moved to the current value (if that is empty) and the initial value is cleared.
- Its current value is stored in `.postfree/state.json` encrypted with the operating system's keyring: DPAPI for your Windows user, the macOS Keychain, or libsecret (`secret-tool`) on Linux. On macOS and Linux the file only holds a reference to the keyring entry.
- If no keyring is available, saving fails with "No OS keyring is available…" and nothing is written in plain text.
- A secret stored by another user or machine can't be read; it is kept in the file but not used.

`.postfree/` is git-ignored, so current values and secrets are never committed or synced to a server. Unsaved edits in the Variables tab are not kept in the session file either, because they may hold secrets.

**Preferences > General > Reveal passwords** shows secret values in clear in the editors.

A variable named like a secret (`password`, `token`, `apiKey`, `secret`, `Authorization`…) that isn't one and has an initial value shows a warning sign in place of its lock: that value is shared through the workspace and git. Click it to make the variable a secret; saving moves the value to your current value.

## Variables in editors

Text boxes that accept variables (the URL, key-value cells, auth fields and others) and the code editors (bodies, scripts) highlight every `{{…}}` token:

| Marker | Meaning |
|---|---|
| Accent tint | A defined variable. |
| Its own colour | A dynamic variable. |
| Red underline | Not defined in any scope. |

Hovering a token shows its value and scope (for example `{{baseUrl}} = https://api.example.com` and `Environment · Staging`). Secrets show as `••••••••`. A value that contains other variables shows what it resolves to. Hovering a dynamic variable shows its description and a sample value.

Ctrl+Click (Cmd+Click on macOS) on a variable opens where it is defined, scrolls to its row, selects its value and outlines the row until you move to another one: the collection's **Variables** tab, the **Globals** section, or the environment the request resolves it from in the Variables tab. Ctrl+Click on an undefined variable adds a row with that name to that environment.

Right-click in a key-value cell or an editable code editor for **Insert variable**, which lists every variable in scope grouped by scope, plus **Fake data…** (a searchable picker of dynamic variables with sample values) and **Prompt…** (inserts `{{$prompt "Value"}}` with the label selected).

**Autocomplete:** in every text box and editor that takes variables (the URL, params, headers, auth, form fields, bodies and message editors), **Ctrl+Space** suggests the variables in scope and inserts `{{name}}` at the caret, and typing `{{` suggests names as you type, filtered by what follows. Dynamic variables are listed too, and the infrastructure inventory's `infra.*` values are a submenu (`infra.`, then an item, then its fields). Up and Down pick, Enter or Tab accept, Esc closes.

In script editors, typing `{{` suggests variable names. See [Scripts](scripts.md).
