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
| 1 (highest) | **Local** | Scripts, with `pm.variables.set`, for the current send only. | No |
| 2 | **Data** | The current row of a collection runner data file. | No |
| 3 | **Environment** | The active environment: its current value if one is set on this machine, else its initial value. | Initial values only |
| 4 | **Collection** | The **Variables** tab of the request's collection. | Yes |
| 5 (lowest) | **Globals** | The **Globals** section of the environments tab. | Yes |

Hovering a variable shows which scope its value comes from (see [Variables in editors](#variables-in-editors)). For the script API, see [pm API reference](pm-api.md); for data files, see [Collection runner](collection-runner.md).

## Collection variables

Open a collection's settings (Enter on the collection, or click the collection picker's name in the sidebar) and use the **Variables** tab. Folders don't have variables. Collection variables are saved with the collection and apply to every request in it. Save with Ctrl+S.

## Globals

Globals apply to every request in the workspace. Edit them in the environments tab, **Globals** section, and save with Ctrl+S. They are stored in `workspace.json` and shared with everyone who has the workspace, so keep secrets in an environment instead.

## Environments

An environment is a named set of variables, such as `baseUrl` and `token`, stored as its own file in the workspace's `environments/` folder. Only one environment is active at a time; with **No environment** selected, only the other scopes apply.

### Creating and managing environments

| Action | How |
|---|---|
| Create | The **+** button in the sidebar's ENVIRONMENTS section, **File > New > Environment**, the sidebar's **New…** > **Environment**, or **New** in the environments tab. New environments are named "New Environment". |
| Edit | Click the environment in the sidebar, choose **Edit** in its context menu, or open **Workspace > Environments**. |
| Rename | **Rename** (F2) in the sidebar, or the name box in the environments tab. |
| Duplicate | **Duplicate** in the sidebar's context menu creates "<name> Copy" with the same variables and your current values. |
| Delete | **Delete** in the sidebar, or the delete button in the environments tab. Both ask first; deleting also removes the environment's local current values. |

### The environments tab

**Workspace > Environments**, or the gear in the sidebar's ENVIRONMENTS section, opens the environments tab. It has two sections:

- **Environments**: the list of environments with **New**, a delete button and a save button. Selecting one shows its name and its variables grid.
- **Globals**: the globals grid.

The variables grid has these columns:

| Column | Meaning |
|---|---|
| checkbox | Enabled. Disabled variables are ignored. |
| **Variable** | The name. |
| **Initial value** | Saved in the environment file and shared with the workspace. |
| **Current value** | Stays on this machine and overrides the initial value. |
| lock toggle | Secret: the values are masked and never written to the shared file. |

Creating and deleting environments take effect at once. Names, variables and globals are saved with Ctrl+S or the save button.

### Choosing the active environment

- The environment picker in the toolbar.
- The environment item in the status bar, or Ctrl+E (**Workspace > Switch environment…**), which opens the palette's environment list.
- The circle before an environment's name in the sidebar (click the check mark of the active one to deactivate it).

The active environment is remembered per workspace on this machine (in `.postfree/state.json`), so teammates can use different environments without affecting each other.

The **peek** button (the eye next to the toolbar's environment picker) lists the active environment's enabled variables with their effective values (the current value when set, else the initial value), secrets masked, and has an **Edit** link.

**Send with environment** in the menu next to **Send** sends a request once with another environment. See [HTTP requests](http-requests.md#sending).

## Initial and current values

Each environment variable has two values:

- The **initial value** is part of the environment file, committed to git and shared with the workspace.
- The **current value** is yours. It lives only in `.postfree/state.json` on this machine and, when set, overrides the initial value.

An empty current value means "use the initial value". When a script changes an environment variable during a send (`pm.environment.set`), the new value is stored as the variable's current value, and a variable a script removes loses its current value. A variable that a script creates but the environment doesn't define appears in the editor as a row with only a current value.

Script changes to globals, collection variables and local variables only last for that send.

## Secrets

Toggle the lock on a variable row to make it a secret:

- Its values are masked in the grid (shown while you edit the cell) and in tooltips, the peek list and variable hovers.
- Its initial value is never written to the shared environment file. When you save, a value typed into the initial value of a secret is moved to the current value (if that is empty) and the initial value is cleared.
- Its current value is stored in `.postfree/state.json` encrypted with the operating system's keyring: DPAPI for your Windows user, the macOS Keychain, or libsecret (`secret-tool`) on Linux. On macOS and Linux the file only holds a reference to the keyring entry.
- If no keyring is available, saving fails with "No OS keyring is available…" and nothing is written in plain text.
- A secret stored by another user or machine can't be read; it is kept in the file but not used.

`.postfree/` is git-ignored, so current values and secrets are never committed or synced to a server. Unsaved edits in the environments tab are not kept in the session file either, because they may hold secrets.

**Preferences > General > Reveal passwords** shows secret values in clear in the editors.

## Variables in editors

Text boxes that accept variables (the URL, key-value cells, auth fields and others) and the code editors (bodies, scripts) highlight every `{{…}}` token:

| Marker | Meaning |
|---|---|
| Accent tint | A defined variable. |
| Its own colour | A dynamic variable. |
| Red underline | Not defined in any scope. |

Hovering a token shows its value and scope (for example `{{baseUrl}} = https://api.example.com` and `Environment · Staging`). Secrets show as `••••••••`. A value that contains other variables shows what it resolves to. Hovering a dynamic variable shows its description and a sample value.

Ctrl+Click (Cmd+Click on macOS) on a variable opens where it is defined: the collection's **Variables** tab, the **Globals** section or the environments tab. Ctrl+Click on an undefined variable adds a row with that name to the selected environment in the environments tab.

Right-click in a key-value cell or an editable code editor for **Insert variable**, which lists every variable in scope grouped by scope, plus **Fake data…** (a searchable picker of dynamic variables with sample values) and **Prompt…** (inserts `{{$prompt "Value"}}` with the label selected).

**Autocomplete:** in every text box and editor that takes variables (the URL, params, headers, auth, form fields, bodies and message editors), **Ctrl+Space** suggests the variables in scope and inserts `{{name}}` at the caret, and typing `{{` suggests names as you type, filtered by what follows. Dynamic variables are listed too, and the infrastructure inventory's `infra.*` values are a submenu (`infra.`, then an item, then its fields). Up and Down pick, Enter or Tab accept, Esc closes.

In script editors, typing `{{` suggests variable names. See [Scripts](scripts.md).
