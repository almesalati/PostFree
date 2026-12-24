# Database diagrams (ERD)

A diagram tab draws the tables of a database as boxes with their columns, and the foreign keys between them as lines in crow's foot notation. It is also a designer: change tables, columns, keys and relationships on the canvas, then review the SQL that makes the database match and apply it. A diagram without a connection is a **model**: design tables first and generate the `CREATE` script for PostgreSQL or SQLite.

## Open a diagram

| Where | What opens |
| --- | --- |
| Right-click a connection, a database or a schema in the [Databases](databases.md) explorer > **Open diagram** | The diagram of that target. The first time, a diagram file is created beside the connection. |
| Workspace > **Databases > Open diagram** | The diagram of the explorer's selection (else the first connection). |
| Workspace > **Databases > New diagram…**, or **New diagram…** in the explorer's menu | A new model-first diagram, without a connection. |
| Double-click a diagram in the explorer | That diagram. |

A diagram of a PostgreSQL database shows every user schema; one opened on a schema shows only that schema. Tables and views are read with a few catalog queries, so a database of hundreds of tables opens in one round trip per kind of object. The layout is computed off the UI thread.

Diagrams appear in the explorer under their group, with the connection's name beside them (model-first diagrams: the engine). Right-click one to open, rename or delete it; deleting a diagram never touches the database.

## Reading a diagram

![A diagram of a shop database: seven tables joined by crow's foot relationships, with the minimap in the corner](../images/user-guide/erd.png)

- Each table shows its columns: a key icon for primary key columns, a link icon for foreign key columns, the type on the right. A `?` after the type means the column accepts NULL; `U` means unique. Views are drawn in italics.
- A relationship runs from the referencing column to the referenced one. At the referencing end, a crow's foot means many rows; a bar means one-to-one (the column is unique or is the key). At the referenced end, two bars mean exactly one; a circle and a bar mean zero or one (the foreign key column accepts NULL). Self-references loop back into the same table; composite foreign keys draw one line.
- Lines are orthogonal and are routed through the gaps between tables, around the boxes in the way.
- **Hover** a relationship to highlight it and its columns in both tables; its tooltip shows the columns, the cardinality and the `ON DELETE` / `ON UPDATE` actions. Hover a column for its full definition.
- **Click** a table to select it: its relationships turn the accent colour and its properties open on the right.

### Navigate

| Do | To |
| --- | --- |
| Wheel, Shift+wheel | Scroll vertically, horizontally |
| Ctrl+wheel | Zoom at the pointer |
| Middle-drag, or Space+drag | Pan |
| `+` / `-` | Zoom in / out |
| **Fit** (`Shift+1`) | The whole diagram in view |
| Minimap (bottom right) | Click or drag to move the view |
| **Find a table** | Type part of a name, pick one: it is selected and centred (a hidden schema is shown) |

Zoomed out, tables lose their columns and show only their names in large type; further out, only tinted boxes remain. While the zoom is changing, column rows wait until the wheel rests, so zooming stays smooth on large diagrams.

### Schemas and colours

- **Schemas** (shown when there is more than one) hides or shows the tables of a schema.
- The **Colour** button colours the selected tables, notes and areas. With **Colour by schema** (in the layout menu) tables take their schema's colour instead.
- **Collapse to keys** (right-click, or the layout menu) shows only a table's key and foreign key columns.

## Designing

Every change below is one undo step: **Ctrl+Z** undoes, **Ctrl+Y** (or Ctrl+Shift+Z) redoes. On a diagram of a database, the first change starts a **design**: the toolbar shows **Changes not applied** until you apply or **Discard** it. The design is saved in the diagram file, so it survives a restart and can be shared through git.

### Tables and columns

- **Table** on the toolbar, `Insert`, a double-click on empty space or **New table here** adds a table with an `id` key (an identity on PostgreSQL, the rowid on SQLite).
- The properties panel edits the selected table: name, comment, and its columns. Each column row has the key toggle, the name, the type (pick from the engine's types or write any), and **not null**; expand a row for **unique**, **identity**, the default expression, a comment and **move up**. Fields apply when they lose focus.
- The PostgreSQL type list includes `uuid`, `jsonb`, arrays (`text[]`, `integer[]`…), `numeric(p,s)`, `timestamptz`, `serial` and `bigserial`; SQLite lists its type affinities.
- Renaming a table or a column renames it everywhere the design uses it: foreign keys of other tables, indexes and checks. The migration renames it in the database instead of dropping and re-adding it.
- **Delete** removes the selected tables (and the foreign keys that point at them), notes and areas.

### Relationships

- Hover a column: a dot appears at the right end of its row. Drag the dot onto a column of another table (or of the same table) to add a foreign key. Dropping on a table's header uses its primary key. The referencing column takes the referenced column's type: a reference to a `uuid` key becomes `uuid`, a reference to a `serial` becomes `integer`.
- Right-click a relationship to set **On delete** and **On update** (no action, restrict, cascade, set null, set default) or delete it; the same settings are in the table's properties under **Relationships**. Click a relationship and press **Delete** to remove it.

### Uuid primary keys

**Uuid key** (toolbar, properties panel, right-click) turns the selected tables' key into a generated uuid; foreign keys that reference it take the matching type.

| Engine | Column |
| --- | --- |
| PostgreSQL | `uuid NOT NULL DEFAULT gen_random_uuid()` |
| SQLite, as TEXT | `TEXT` with a default that generates a random version 4 uuid in its 36-character form, and a `CHECK` on its length and hyphens |
| SQLite, as BLOB | `BLOB` with `DEFAULT (randomblob(16))` and a `CHECK` that it is a 16-byte blob |

### Indexes and checks

Under **Indexes** add an index, name it, list its columns (or expressions) separated by commas and tick **Unique**. Under **Checks** add a check constraint with its expression.

### Notes and areas

- **Note** adds a sticky note; double-click it to write. Drag its bottom-right corner to resize it.
- **Area** adds a titled, tinted region; with tables selected, it is drawn around them. Moving an area moves the tables inside it. Double-click its title to rename it.

### Arrange

- Drag tables to move them; drag on empty space for a marquee (Shift or Ctrl adds to the selection); Ctrl+click toggles a table; `Ctrl+A` selects everything.
- Arrow keys move the selection one grid step, Shift+arrow ten. **Snap to grid** (layout menu) rounds drops to the grid.
- **Align** (left, centres, right, top, middles, bottom) and **Distribute** (horizontally, vertically) are in the layout menu and the right-click menu of a multiple selection.
- **Auto layout** arranges every table again: referenced tables to the left of the tables that reference them, related groups together, unrelated tables in rows.

## Changes → SQL

**Review SQL** compares the design with the database it was read from and shows the migration script:

- `CREATE TABLE` for new tables (foreign keys are added after all tables exist, so tables may reference each other in any order);
- renames of tables and columns, added and dropped columns, type, nullability, default and identity changes, primary keys, unique constraints, checks, indexes and foreign keys;
- `DROP TABLE` for deleted tables; comments on PostgreSQL.

On **SQLite**, `ALTER TABLE` can only rename and add simple columns. Any other change to a table rebuilds it the way SQLite documents: create the new table, copy the rows, drop the old one, rename the new one into place, then re-create its indexes and triggers. Foreign keys are switched off around the transaction and checked with `PRAGMA foreign_key_check` before it commits.

- **Copy script** copies it; **Open in a query tab** opens it in a [query tab](databases.md) to run or edit yourself.
- **Apply** runs the whole script in one transaction. Steps that delete data (a dropped table or column) are listed and need your confirmation first. If any statement fails, everything is rolled back and nothing changes; the message names the failing step. After a successful apply, the diagram shows the database again and the undo history starts over.

For a model-first diagram, the button is **Generate DDL**: the `CREATE` script of the model for the engine picked on the toolbar (PostgreSQL or SQLite).

**Copy DDL of the selection** (`Ctrl+C` on the canvas, the export menu, right-click a table) copies the `CREATE` statements of the selected tables, or of all of them when none is selected.

## Export

The export menu saves the whole diagram (the shown schemas, with notes and areas) as a **PNG** image (up to 8192 pixels on its longer side) or an **SVG** file, in the current theme's colours.

## Shortcuts

On the canvas:

| Keys | Action |
| --- | --- |
| `Ctrl+Z` / `Ctrl+Y` | Undo / redo (also `Ctrl+Shift+Z`) |
| `Delete` | Delete the selection, or the selected relationship |
| `Ctrl+A` | Select every table, note and area |
| `Ctrl+C` | Copy the `CREATE` statements of the selection |
| `Shift+1` | Fit the diagram in view |
| `Insert` | New table in the middle of the view |
| Arrow keys | Move the selection a grid step (Shift: ten) |
| `+` / `-` | Zoom |
| `Esc` | Clear the selection |

The rebindable ones are in Preferences > Keyboard, area **Diagram**.

## Limits

- Views are drawn but not designed: their definitions are not edited, and the migration never drops or changes them.
- Moving a table to another schema is not a migration step; create the table in the new schema instead.
- A type change is an `ALTER COLUMN … TYPE … USING column::type` (PostgreSQL) or a table rebuild (SQLite). A change the database can't convert (an `integer` key to `uuid`) needs a data migration of your own: **Apply** stops with the database's error and changes nothing.
- On PostgreSQL, partial (`WHERE`) and `INCLUDE` parts of indexes are not read: an index that changes is re-created without them. On SQLite, expression indexes are read with `?` for the expression.
- The SQLite BLOB uuid default is 16 random bytes without the version bits set.

## Workspace files

A diagram is a file `databases/[<group>/]<name>.erd.json` beside its connection. It holds the target (connection, database, schemas), each table's position, colour and collapsed state, notes and areas, and the pending design (for a model-first diagram: the model). See [Files](../workspace-format/files.md#diagrams-erdjson) for the format. Diagrams sync through git and live collaboration like the other workspace files; an open diagram takes a teammate's version when it arrives.
