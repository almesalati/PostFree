# Script library

The script library keeps the workspace's shared code in folders: **JavaScript modules** that any request script loads with `require`, and **SQL scripts** that open in a query tab. It lives in the workspace's `scripts/` folder as plain `.js` and `.sql` files, so it is versioned and synced with git and shared with teammates like requests, and it diffs and merges like code.

## The Scripts pane

Open it from the sidebar's **Scripts** tab (`Ctrl+Alt+J`), or **Workspace > Scripts**. It shows `scripts/` as a tree of folders, modules and SQL scripts.

| Action | How |
| --- | --- |
| New module, SQL script or folder | The buttons at the top, or right-click. It goes in the selected folder (or the selected file's folder). |
| Open | Double-click or `Enter`. A module opens in its editor tab; a SQL script opens in a query tab. A folder opens or closes. |
| Rename | `F2` or right-click > **Rename…**. A module keeps its `.js`, a SQL script its `.sql`; open tabs follow the file. |
| Move | Drag a script or folder onto another folder (or onto a file in it); drop it on the empty space below the tree to move it to the top. Or right-click > **Move to folder…** and type the folder's path, such as `auth/tokens` (made if missing; empty for the top). Open tabs follow the file. Ctrl+click or Shift+click selects several rows; dragging one of them, or **Move to** on it, moves them all (a row inside a selected folder goes with its folder). |
| Delete | `Delete` or right-click > **Delete…** (a folder goes with everything in it). |
| Copy the `require` line | Right-click a module > **Copy require(…)**. |
| Reload | The reload button reads `scripts/` again. Pulls and teammates' changes show up by themselves. |

When the library is empty, the pane explains what it is for, with **New script** and **New SQL** buttons.

## JavaScript modules

A module's tab shows where the file is, the line that loads it (with a copy button) and an editor with the same autocomplete as request scripts. `Ctrl+S` saves it. A new module starts as:

```javascript
// Load it in a request script: const helpers = require('scripts/helpers');

module.exports = {
  hello: (name) => `Hello, ${name}!`,
};
```

Load a module in any pre-request or post-response script (or a collection's or folder's) by its path under `scripts/`, without `.js`:

```javascript
const auth = require('scripts/auth/login');
pm.request.headers.upsert({ key: 'Authorization', value: auth.header(pm.environment.get('user')) });
```

Typing `require('` suggests the library's modules (`scripts/…`) and then the bundled libraries; keep typing to narrow it, `Ctrl+Space` brings the list back.

Modules are CommonJS: put what they share in `module.exports` (or on `exports`). Inside a module, `require('./format')` and `require('../shared/dates')` load other modules relative to its folder, and `require('lodash')` and the other [bundled libraries](scripts.md#libraries) work as in a script. A module can use `pm` like the script that loaded it. Each module runs once per script run, however many times it is required.

A path that leaves `scripts/` (`require('scripts/../x')`), a missing file and a `.sql` file fail with an error that says why. Modules load only in the app, from the open workspace.

## SQL scripts

A SQL script opens in a [query tab](databases.md#query-tabs) titled with its name. Pick a connection and run it; `{{$prompt}}` values are asked as in any query ([Values asked when a query runs](databases.md#values-asked-when-a-query-runs)). **Save** (`Ctrl+S`) writes it back to its file, with a first comment line that remembers the connection and database it was saved with, so it reopens on them. A query tab's **Open** menu lists the library's SQL scripts after the saved queries, and the **Databases** sidebar lists them under **SQL scripts**. A script reopened with the workspace waits for its connection while the connections load, so saving it keeps the connection it had.

Saved queries (`databases/`, listed in the Databases sidebar under their connections' groups) stay as they are; the library is for SQL you want to keep in folders of its own, next to the JavaScript that goes with it.

## Files

See [Files](../workspace-format/files.md#script-library) for the layout.
