# Databases (SQL client)

PostFree includes a SQL client for **PostgreSQL** and **SQLite**: a database explorer, query tabs with schema-aware autocomplete, a results grid that understands column types, a table data editor, query plans, object properties and generated DDL, and a dashboard for PostgreSQL servers. Scripts can read from a database with `pf.sql.query`.

Connections, server groups and saved queries are workspace files, so they are versioned and synced with git and shared with teammates like requests. Passwords are not: they stay on your computer.

## Opening it

| From | Opens |
| --- | --- |
| The **Databases** tab of the sidebar (View > **Panels > Databases**, `Ctrl+Alt+D`) | The explorer. |
| Workspace > **Databases > New query** (`Ctrl+Alt+Q`) | A query tab on the selected connection. |
| Workspace > **Databases > New connection…** | The connection dialog. |
| Workspace > **Databases > New group…** | A new server group. |
| Workspace > **Databases > Server dashboard** | The dashboard of the selected PostgreSQL connection. |
| Workspace > **Databases > Open diagram** / **New diagram…** | A [diagram](erd.md) of the selected database, or a new model. |

Every entry is also in the [command palette](command-palette.md): type `databases`.

## Connections and groups

**New connection** asks for:

| Field | PostgreSQL | SQLite |
| --- | --- | --- |
| Name | How the explorer and scripts call it (`pf.sql.query('orders', …)`); unique in the workspace. | Same. |
| Host, port, database, user | The server to connect to; the database is the one opened first. | – |
| Password | Stored in `.postfree/`, protected by the OS keyring. Never in the workspace files, never sent to a collaboration server. | Only for encrypting SQLite builds. |
| SSL mode | Prefer, Disable, Allow, Require, Verify CA, Verify full. | – |
| Database file | – | A path; inside the workspace it is stored relative to it. **Create new…** makes an empty database. |
| Extra connection options | Connection-string keywords, such as `Timeout=30;Application Name=reports`. | Same. |
| Read-only | Queries run in read-only transactions; the data editor is off. | The file opens read-only. |

**Advanced** opens a property grid with the rest of the connection's settings, by category (only the ones for its engine show):

| Category | Settings |
| --- | --- |
| Connection | Connect timeout, keepalive, application name, search path (PostgreSQL) |
| SSL | Root certificate, client certificate and key (with a file picker), and the key's passphrase (kept locally, like the password) |
| Pooling | On or off, minimum and maximum pool size, connection lifetime |
| Behaviour | Statement timeout, rows per fetch, confirmation before DROP, TRUNCATE, or DELETE / UPDATE without WHERE, auto-commit |
| SQLite | Journal mode, foreign keys, busy timeout, cache size |

Settings left at their defaults are not written to the connection file.

Every text field may hold `{{variables}}`. They are resolved with the active environment, so one connection can follow the environment: `{{dbHost}}` points at the staging server in the Staging environment and at production in Production. **Test connection** opens and closes a connection with the current values.

Connections live in **groups** (folders) in the explorer. Groups nest. Drag a connection, group, saved query or diagram onto a group (or onto anything in it) to move it there, or onto empty space to move it to the top level; a group moves with everything in it, and can't go into itself. **Move to** on the right-click menu does the same from the keyboard. Groups and connections keep the order you give them: drop one onto a connection (or onto a group's top edge) to put it in front of that row. Saved queries and diagrams are listed by name. Ctrl+click or Shift+click selects several rows; dragging one of them, or **Move to** on it, moves them all (a row inside a selected folder goes with its folder). Rename and delete are on the right-click menu, and on F2 and Delete.

## Explorer

The explorer reads the server only when you expand a level: databases, then schemas, then folders of tables, views, materialized views, functions, sequences, indexes, triggers and types (SQLite: tables, views, indexes and triggers), then a table's columns. What is loaded stays until **Refresh**. The filter box narrows the names loaded so far.

Double-click a table or view to see its data. Double-click another object to see its properties, or a saved query to open it. Right-click for the rest: **New query**, **New statement** (a `SELECT`, count, `INSERT`, `UPDATE` or `DELETE` for the table, whose values are asked when you run it), **Insert name into the query**, **View data**, **Properties**, **Generate DDL**, **Server dashboard** (PostgreSQL), **Refresh**, **Copy name**, and **Drop…**. Drop shows the statement and asks before running it.

On a database (and on a SQLite connection, which is its database) the menu also has:

- **New table…**: a query tab with a `CREATE TABLE` template keyed by a UUID the database makes: `uuid DEFAULT gen_random_uuid()` on PostgreSQL, a random version 4 UUID as text on SQLite.
- **New schema…** and, on a PostgreSQL connection, **New database…**.
- **Maintenance**: **Vacuum**, **Analyze** and **Reindex**, plus **Integrity check** and **Optimize** on SQLite. They run in a query tab, outside any transaction, so their output shows under **Messages**.
- **Back up file…** (SQLite): a consistent copy of the database file, safe while it is in use.
- **Copy connection URL**: `postgresql://user@host:port/database?sslmode=…` or `sqlite:///path`, with the environment's variables filled in and never the password.
- **Drop database…** (PostgreSQL): type the database's name to confirm. Its open sessions are ended (PostgreSQL 13 and later).

## Query tabs

A query tab has a SQL editor, the connection and database pickers, and the output below it.

| Action | Shortcut |
| --- | --- |
| Run the selection, or the statement at the caret | `Ctrl+Enter` |
| Run every statement | `Ctrl+Shift+Enter` |
| Cancel the running query | `Esc` |
| Explain the statement at the caret | `Ctrl+Shift+E` |
| Explain analyze | `Ctrl+Alt+E` |
| Format the SQL | `Shift+Alt+F` |
| Comment or uncomment the selected lines | `Ctrl+Shift+/` |
| Suggestions | `Ctrl+Space` (they also open while you type and after a dot) |

The right-click menu of the editor has the same actions, next to the usual editing ones.

**Connection and database:** a new query starts on the ones of the database tab you are in, else on the last ones you picked. What you pick is remembered on this computer for each saved query and script, also before you save; saving writes it into the file. While a query runs or a transaction is open the pickers are locked. A saved query whose connection isn't in the workspace (another branch, not pulled yet) opens without one and gets it when it is back; it never runs on another connection unless you pick it. To move the open query to a connection or database from the explorer, right-click it there and choose **Use in the current query**.

**Autocomplete** knows the connection's schemas, tables, views, columns and functions, and follows the structure of the statement at the caret:

- After `alias.` it offers that table's columns; after `schema.`, the schema's tables.
- After `FROM`, `JOIN`, `UPDATE` or `INTO` it offers the statement's CTEs first, then tables and views.
- A CTE (`WITH x AS (…)`, also `WITH RECURSIVE`) is a table whose columns come from its column list `WITH x(a, b)` or from its `SELECT` list (`expr AS alias`, `t.col`, `t.*`). A derived table `(SELECT …) AS sub` offers the subquery's columns.
- Inside a subquery you get that subquery's tables. Outer tables are available through their aliases, for correlated conditions such as `o.user_id = u.id`.
- Inside `INSERT INTO t (…)` it offers only `t`'s columns. `UPDATE t SET`, `DELETE FROM t WHERE`, `DELETE … USING` and `RETURNING` offer the target's columns. `JOIN … USING (…)` offers bare column names.
- Elsewhere it offers the columns of the tables in scope, then functions and keywords. When two tables share a column name, the suggestion is qualified with the table's alias.

**Format SQL** (`Shift+Alt+F`) puts each clause on its own line. `AND` and `OR` in `WHERE`, `HAVING` and `ON` start their own lines. Subqueries and CTE bodies are indented inside their parentheses. A select list stays on the `SELECT` line when it fits in 80 columns; otherwise each item gets its own line. In a `CASE`, each `WHEN` and `ELSE` is indented and `END` lines up with the `CASE`. Strings, dollar-quoted bodies, quoted names and comments are kept exactly as written. Keywords get the case chosen in **Preferences > SQL**. Formatting already formatted SQL gives the same text.

Each statement runs on its own, in order, so every statement reports its own row count, time and error. An error stops the run, puts the caret where the server says it is and underlines it with a red wavy line: the token the server points at (PostgreSQL gives its position; for SQLite, the token or the missing table or column its message names), or the whole statement when it doesn't say. Rest the pointer on the underline to read the message; editing the text clears it. A position after a `{{$prompt}}` points at the text as you typed it, not at the filled-in value. When the editor holds several statements, a light wash shows the one `Ctrl+Enter` runs. PostgreSQL notices (`RAISE NOTICE`) show under **Messages**. The tab keeps one connection open, so a `BEGIN` in one run is still open in the next.

**Transactions:** while the tab is inside a transaction (after a `BEGIN`, or every run when the connection's **Auto-commit** setting is off), the toolbar shows **Transaction open** with **Commit** and **Roll back**. Nobody else sees the changes until you commit; closing the tab rolls them back. **Explain analyze** inside an open transaction rolls back to a savepoint, so the rest of your transaction stays.

A result shows its first 1,000 rows. **Fetch more** reads the next 1,000 of the last statement's result. When a large result is followed by more statements, the rows past the first 1,000 are counted and not kept, so the rest of the script runs. To page through such a result, click **Run alone** under its message in **Messages**: the statement runs by itself and **Fetch more** pages through all of it.

**History** lists your recent runs on this computer (`.postfree/sql-history.jsonl`). Click one to bring its SQL back; undo returns the text it replaced. Right-click it to insert it at the caret, open it in a new tab on the connection it ran on, or copy it.

**Saved queries:** **Save** (`Ctrl+S`) stores the query as a workspace file under `databases/`, so it syncs with git and teammates get it too. Saving again overwrites the file; **Save as new query…** makes a copy. To open a saved query, click **Open** in any query tab's toolbar and pick it (queries in a group show as `Group / Name`), or double-click it in the **Databases** sidebar, where it sits under its group next to the connections. The sidebar also lists the [script library](script-library.md#sql-scripts)'s SQL scripts under **SQL scripts**, in their folders (folders holding only JavaScript modules are left out; an empty one shows, to file scripts in); double-click one to open it. Right-click there for **New SQL script…** and **New script folder…** (in the folder you clicked), **Move to**, **Rename…** and **Delete…**, or drag a script or script folder onto another script folder. **New SQL script…** is on the menu of every other row too. It opens in its own tab on the connection and database it was saved with; a query that is already open is brought to the front.

![A query tab: the explorer on the left, a SQL join in the editor and its rows in the results grid](../images/user-guide/databases-query.png)

### Values asked when a query runs

Put `{{$prompt "Label"}}` in a query for a value you type each time it runs, such as a customer id or a date range. **Prompt** in the toolbar inserts one of each type at the caret, its label selected to type over.

```sql
SELECT * FROM orders
WHERE status = {{$prompt "Status" options="open,paid,shipped"}}
  AND created >= {{$prompt "Since" date}}
LIMIT {{$prompt "Limit" int default=100}}
```

**Run**, **Run all** and **Explain** first show a **Values for <query>** dialog with one field per prompt (the same label used twice is one field), then run with the values. Each type has its own editor and check, and the value is written into the statement as a literal of that type, quoted and escaped for the database, so a value can never change the statement:

| Type | Editor | Written as (PostgreSQL / SQLite) |
|---|---|---|
| `text` (the default) | Text box | `'it''s'` (PostgreSQL uses `E'…'` when the value has a backslash) |
| `number`, `int` | Text box, checked as a number (`.` for decimals) or a whole number | `12.5` |
| `date` | Date picker | `DATE '2026-01-31'` / `'2026-01-31'` |
| `datetime` | Text box, `yyyy-MM-dd HH:mm` | `TIMESTAMP '2026-01-31 09:30:00'` / `'2026-01-31 09:30:00'` |
| `bool` | Checkbox | `TRUE`/`FALSE` / `1`/`0` |
| `options="a,b,c"` (or `list`) | Drop-down of the choices | `'b'` |
| `raw` | Text box | As typed: for a table or column name. Only raw prompts can change the SQL. |
| `secret` (with any type) | Password box | As its type; never remembered, and masked in messages |

Write the type after the label (`{{$prompt "Since" date}}`) or as `type=date`. An empty value is `NULL`, except text and list ones (an empty string) and raw ones (nothing). Every non-secret value is remembered on this computer (`.postfree/`) and offered next time; untick **Remember** to forget it. The history keeps the query with its prompts, not the values. See [Prompt](dynamic-variables.md#prompt) for the full syntax.

A query tab with unsaved text (a new query with anything typed, or a saved query you changed) shows the unsaved dot, and closing it or the app asks first. **Save** there asks for a name for a new query; cancelling the name keeps the tab open. **Discard** on a new query closes it. Query, table data, properties and dashboard tabs come back when you reopen the workspace, with a query's unsaved text; a tab waits for its connection while the workspace's connections load.

## Results grid

The grid draws only the rows and columns in view, so large results scroll smoothly.

- Each column header shows the name, the database type and a sort arrow. Click a header to sort the rows read so far: numbers sort by value, booleans false first, NULLs first. **Filter rows** keeps the rows where any cell contains the text.
- Numbers are right-aligned and keep their exact value. PostgreSQL `numeric` is never rounded through a float.
- **NULL** shows in italics and looks different from an empty string.
- **JSON** (and JSON stored in SQLite `TEXT`) shows on one line with a JSON badge.
- **Binary** shows its detected type and size, such as `PNG image · 12.4 KB`, never raw bytes.
- **Arrays** show as `[1, 2, 3]` with a count badge. Booleans show as `✓ true` and `✗ false`. A timestamp with a time zone shows your local time in its tooltip.
- **GUIDs**: `uuid`, `guid` and `uniqueidentifier` columns are UUID columns. A 16-byte BLOB in such a column, or in a column named `id`, `…_id` or `…Id` that has no type or just `BLOB`, shows as its GUID (`0f8fad5b-d9cb-469f-a165-70867728950e`), read in .NET's byte order as Microsoft.Data.Sqlite writes it. Copy, export, sort and filter use that text. GUIDs stored as text show as they are.
- Columns size themselves to the first 100 rows, up to about 40 characters; a longer value ends in `…` and shows whole in its tooltip and the viewer. Drag a header's right edge to resize a column, or double-click it to fit the column to its content.
- Values larger than 256 KB are read only up to that size for the grid. **Load full value** (in the right-click menu and the value viewer) reads one again whole, by its row's key: the column must come straight from a table, and the result must include that table's primary key (or, in SQLite, its `rowid`: `select rowid, * from t`). For a computed column, or when the key isn't in the result, the viewer says why. The value is read on a connection of its own, so a row only visible inside the tab's open transaction can't be read again, and a value that changed since the query ran isn't loaded.
- Select with the mouse, Shift and the arrow keys, or `Ctrl+A`. `Ctrl+Arrow` jumps to the first or last row or column, `Home` / `End` to the row's first or last cell, `Ctrl+Home` / `Ctrl+End` to the first or last cell, and `Page Up` / `Page Down` by a screen; add Shift to any of them to extend the selection. `Ctrl+C` copies tab-separated values (`Ctrl+Shift+C` adds the headers). The right-click menu (`Shift+F10` from the keyboard) also copies as CSV, JSON, a SQL `INSERT` or a list for `IN`, copies the column names, sorts by the column, and filters by the cell's value. In a PostgreSQL query result the `INSERT` says `table_name`: put the table's name there.
- **Export** writes CSV or JSON. JSON export keeps JSON values as nested JSON, numbers as numbers and binary as Base64.
- **Screen readers** see the grid as a data grid with its row and column counts: the column headers (name and type), and the rows and cells in view. Moving with the keyboard reads the new cell's value; NULL is read as "null", binary as its type and size, JSON as its one-line text.

Double-click a cell (or press Enter) to open the **value viewer**:

- JSON: formatted text and a tree.
- XML: highlighted text.
- Binary: a hex dump, an image preview, or a text preview when the bytes are UTF-8 text.
- Arrays: a list of items.

The viewer copies the value as text, hex or Base64, and saves it to a file.

## Table data editor

**View data** opens a table a page at a time: 100, 200, 500 or 1,000 rows. Type a `WHERE` condition and press Enter to filter; click a header to sort on the server.

![The data editor on an orders table, with the WHERE box above the rows and paging below](../images/user-guide/databases-table.png)

When the table has a primary key, you can change it:

- Double-click a cell, or start typing on it, to edit it in place. JSON, binary, long and multi-line values open in the value viewer, which can also **Set NULL**, **Load from file** and **Load full value** (for a capped large value). In a UUID column, **Set new UUID** (`Ctrl+Shift+U`, also in the right-click menu) puts a new random UUID in the selected cells.
- **Add row** appends a new row. **Delete rows** (or Delete) marks the selected rows deleted; do it again to keep them.
- Changes stay pending and are highlighted: edited cells, new rows and deleted rows each get their own colour.
- **Save** shows the generated `UPDATE`, `INSERT` and `DELETE` statements, then runs them in one transaction. The statements run with parameters, never with values spliced into the text. If a row was changed or deleted in the meantime, nothing is saved. **Discard** drops the pending changes.
- A JSON column, or a text column holding JSON, only accepts valid JSON.

Without a primary key, a view, or a read-only connection, the editor is read-only and says why.

## Query plans

**Explain** shows the plan of the statement at the caret. PostgreSQL runs `EXPLAIN (FORMAT JSON)`; SQLite runs `EXPLAIN QUERY PLAN`.

The plan opens as a **diagram**: data flows from left to right, from the scans that read tables, through joins, sorts and aggregates, into the result at the far right. Each node is a card with its operation, its relation or condition, its own time or cost, its rows and a bar of its share of the plan. A node's left strip and border warm with that share. Each edge is an arrow into the node it feeds, thicker with the rows it carries and labelled with them. The hottest node is selected, and the panel beside the diagram shows the selected node's numbers and every detail (with nothing selected, it explains how to read the plan). Hover a node for its details and to light its arrows.

The diagram is an editor: drag a node to move it (on an 8 px grid; its arrows follow), and **Reset layout** puts the moved nodes back. Drag the background to pan, use the wheel or the zoom buttons (`+`, `-`) to zoom, double-click the background, press `0` or click **Fit** to see the whole plan, click a node to select it, or walk the plan with the arrow keys (left: into a node's inputs, right: to the node it feeds, up and down: among siblings). The list button switches to the indented **tree**.

Each PostgreSQL node shows its cost, its estimated rows and, with **Explain analyze**, its actual rows, loops and its own time (its children's time subtracted). A bar shows each node's share of the whole plan, so hot spots stand out. When actual and estimated rows differ tenfold or more, the node is marked with ⚠. On SQLite, full table scans are marked.

**Explain analyze** runs the statement. On PostgreSQL it runs inside a transaction that is rolled back, so explaining a `DELETE` deletes nothing.

## Properties and DDL

**Properties** shows an object's facts: kind, owner, rows (an estimate on PostgreSQL, an exact count on SQLite), total and table size, and comment. Facts the engine doesn't report for that object are left out. It also lists the columns with their types, nullability and defaults, the constraints, and the indexes.

The **DDL** tab shows the object's `CREATE` script. On PostgreSQL it is rebuilt from the catalog: tables with their constraints, indexes and comments, views, materialized views, functions, sequences, indexes, triggers, enums, composite types and domains. On SQLite it is the stored definition. **Generate DDL** in the explorer opens the script in a new query tab.

## Server dashboard (PostgreSQL)

The dashboard shows:

- Transactions per second and open connections as sparklines.
- The sessions (`pg_stat_activity`), which you can filter. A session that is idle in a transaction is flagged.
- The locks, and whether each one is granted or waiting.
- The size of each database.

It refreshes every two seconds while the tab is showing, and stops when the tab is hidden.

**Cancel** stops a session's running query. **Terminate** closes the session. Both ask before acting.

## Scripts: `pf.sql.query`

Pre-request and post-response scripts can read from a workspace connection:

```javascript
const rows = pf.sql.query('orders', 'select id, total from orders where customer_id = $1 order by id', [42]);
pf.test('the customer has orders', () => pf.expect(rows.length).to.be.above(0));
pf.environment.set('lastOrderId', rows[rows.length - 1].id);
```

- The first argument is the connection's name.
- The query returns an array of row objects, at most 1,000 rows.
- Parameters are positional (`$1`, `$2`…) on both engines.
- The connection's `{{variables}}` resolve with the script's variables.

The query is read-only, and the database enforces it. On PostgreSQL it runs in a read-only transaction that is rolled back. On SQLite the file opens read-only with `PRAGMA query_only`. Only one statement is accepted. The script timeout bounds the query too.

## Preferences

**Preferences > SQL** holds the SQL client's app-wide choices in a property grid:

- the text a NULL cell shows;
- a date and time format for timestamps (empty: as the database prints them);
- how many characters a cell shows;
- the data editor's page size;
- autocomplete on or off, and whether it opens while you type;
- the keyword case Format SQL uses.

## Workspace files

Connections, groups, saved queries and [diagrams](erd.md) are stored under `databases/`. See [Files](../workspace-format/files.md#databases) for the format. Passwords and the query history are stored in `.postfree/`; see [Local state](../workspace-format/local-state.md).
