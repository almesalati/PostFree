using System.Data.Common;
using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using PostFree.Core.Erd;
using PostFree.Core.Sql;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>
/// The ERD designer's core: reverse engineering, the layered layout and routes, the .erd.json file, design → migration SQL for
/// PostgreSQL and SQLite (renames, rebuilds, uuid keys), applying a migration in one transaction, and SVG export.
/// </summary>
public sealed class ErdTests(ITestOutputHelper output) : IAsyncLifetime
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-erd-" + Guid.NewGuid().ToString("N"));
    string File_ => Path.Combine(_dir, "shop.db");
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    async Task<DbConnection> Sqlite(string sql)
    {
        SqliteEngine.CreateFile(File_);
        var c = await SqlEngines.Sqlite.OpenAsync(new SqlTarget(DbEngine.Sqlite, null, null, null, null, null, null, File_, null, false), null, Ct);
        await Exec(c, sql);
        return c;
    }

    static async Task Exec(DbConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    static async Task<object?> Scalar(DbConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(Ct);
    }

    const string Shop = """
        create table customer (id integer primary key autoincrement, email text not null unique, name text, check (length(email) > 3));
        create table orders (id integer primary key, customer_id integer not null references customer(id) on delete cascade, total real default 0, note text);
        create table line (order_id integer, n integer, sku text, qty integer check (qty > 0), primary key (order_id, n), foreign key (order_id) references orders(id));
        create table shipment (order_id integer, n integer, foreign key (order_id, n) references line(order_id, n));
        create table employee (id integer primary key, boss integer references employee(id) on delete set null);
        create index orders_customer on orders(customer_id);
        create view big as select * from orders where total > 100;
        create trigger orders_touch after update on orders begin select 1; end;
        insert into customer (email, name) values ('a@x.io', 'A'), ('b@x.io', 'B');
        insert into orders (customer_id, total, note) values (1, 10, 'first'), (2, 250, 'second');
        """;

    // ---- Reverse engineering ----

    [Fact]
    public async Task Reads_sqlite_keys_composite_and_self_references_checks_and_autoincrement()
    {
        await using var c = await Sqlite(Shop);
        var m = await ErdReader.ReadAsync(DbEngine.Sqlite, c, null, Ct);
        Assert.Equal(["big", "customer", "employee", "line", "orders", "shipment"], m.Tables.Select(t => t.Name).Order());
        var customer = m.Find("customer")!;
        Assert.True(customer.Column("id")!.Identity);
        Assert.True(customer.Column("email") is { Unique: true, NotNull: true });
        Assert.Equal("length(email) > 3", Assert.Single(customer.Checks).Expression);
        var orders = m.Find("orders")!;
        var fk = Assert.Single(orders.ForeignKeys);
        Assert.Equal(("customer_id", "customer", "id", ErdFkAction.Cascade), (Assert.Single(fk.Columns), fk.RefTable, Assert.Single(fk.RefColumns), fk.OnDelete));
        Assert.Equal("orders_customer", Assert.Single(orders.Indexes).Name);
        Assert.Single(orders.Triggers);
        Assert.Equal(["order_id", "n"], m.Find("line")!.Columns.Where(x => x.PrimaryKey).Select(x => x.Name));
        Assert.Equal(["order_id", "n"], Assert.Single(m.Find("shipment")!.ForeignKeys).RefColumns);
        var self = Assert.Single(m.Find("employee")!.ForeignKeys);
        Assert.Equal(("employee", ErdFkAction.SetNull), (self.RefTable, self.OnDelete));
        Assert.True(m.Find("big")!.IsView);

        // A database read twice is unchanged: no migration.
        var again = await ErdReader.ReadAsync(DbEngine.Sqlite, c, null, Ct);
        Assert.True(ErdSql.Migration(m, again.AsDesign(), DbEngine.Sqlite).IsEmpty);
    }

    // ---- Layout and routes ----

    /// <summary>A schema of <paramref name="tables"/> tables, ~10 columns each, with chains, hubs, composite and self references.</summary>
    internal static ErdModel Generated(int tables, int seed = 7)
    {
        var rnd = new Random(seed);
        var model = new ErdModel();
        for (var i = 0; i < tables; i++)
        {
            var t = new ErdTable { Schema = i % 5 == 0 ? "audit" : "public", Name = $"table_{i:D3}" };
            t.Columns.Add(new ErdColumn { Name = "id", Type = "bigint", PrimaryKey = true, NotNull = true });
            for (var k = 0; k < 9; k++) t.Columns.Add(new ErdColumn { Name = $"col_{k}", Type = k % 3 == 0 ? "text" : k % 3 == 1 ? "integer" : "timestamptz", NotNull = k % 2 == 0 });
            model.Tables.Add(t);
        }
        for (var i = 1; i < tables; i++)
        {
            if (i % 7 == 3) continue; // some loose tables
            var t = model.Tables[i];
            var parent = model.Tables[rnd.Next(0, i)];
            var col = new ErdColumn { Name = $"{parent.Name}_id", Type = "bigint" };
            t.Columns.Add(col);
            t.ForeignKeys.Add(new ErdForeignKey { Name = $"fk_{i}", Columns = [col.Name], RefSchema = parent.Schema, RefTable = parent.Name, RefColumns = ["id"] });
            if (i % 11 == 0) t.ForeignKeys.Add(new ErdForeignKey { Name = $"fk_self_{i}", Columns = ["col_1"], RefSchema = t.Schema, RefTable = t.Name, RefColumns = ["id"] });
        }
        return model;
    }

    [Fact]
    public void Layout_is_deterministic_overlap_free_and_fast_for_500_tables()
    {
        var model = Generated(500);
        var sw = Stopwatch.StartNew();
        var scene = ErdScene.Build(model, new ErdDiagram());
        var ms = sw.Elapsed.TotalMilliseconds;
        output.WriteLine($"layout + routing of 500 tables, {model.Tables.Sum(t => t.Columns.Count)} columns, {scene.Edges.Count} relationships: {ms:F1} ms");
        Assert.True(ms < 3000, $"layout took {ms} ms");

        var again = ErdScene.Build(Generated(500), new ErdDiagram());
        Assert.Equal(scene.Nodes.Select(n => (n.Key, n.X, n.Y)), again.Nodes.Select(n => (n.Key, n.X, n.Y)));

        var boxes = scene.Nodes.Select(n => n.Bounds).ToList();
        for (var i = 0; i < boxes.Count; i++)
            for (var j = i + 1; j < boxes.Count; j++)
                Assert.False(boxes[i].Intersects(boxes[j]), $"{scene.Nodes[i].Key} overlaps {scene.Nodes[j].Key}");

        // Routes are orthogonal, start and end on the boxes' sides, and seldom cross a third box.
        var crossing = 0;
        foreach (var e in scene.Edges)
        {
            Assert.True(e.Points.Length >= 2);
            for (var k = 1; k < e.Points.Length; k++)
                Assert.True(e.Points[k].X == e.Points[k - 1].X || e.Points[k].Y == e.Points[k - 1].Y);
            Assert.True(e.Points[0].X == e.From.X || e.Points[0].X == e.From.X + e.From.Width);
            if (scene.Nodes.Any(n => n != e.From && n != e.To && Segments(e).Any(s => s.Intersects(n.Bounds.Inflate(-2))))) crossing++;
        }
        output.WriteLine($"relationships crossing a box: {crossing} of {scene.Edges.Count}");
        Assert.True(crossing <= scene.Edges.Count / 10, $"{crossing} routes cross a box");

        // Hit testing through the grid finds the box and the column row.
        var n0 = scene.Nodes[42];
        Assert.Same(n0, scene.HitNode(n0.X + 5, n0.Y + 5));
        Assert.Equal("id", n0.ColumnAt(n0.PortY("id"))!.Name);
        var edge = scene.Edges[0];
        var mid = edge.Points[1];
        Assert.Same(edge, scene.HitEdge(mid.X, mid.Y + 1, 4));
    }

    static IEnumerable<ErdRect> Segments(ErdEdge e)
    {
        for (var k = 1; k < e.Points.Length; k++) yield return ErdRect.FromCorners(e.Points[k - 1].X, e.Points[k - 1].Y, e.Points[k].X, e.Points[k].Y);
    }

    [Fact]
    public void New_tables_are_placed_beside_placed_ones_and_placements_are_kept()
    {
        var model = Generated(30);
        var first = ErdScene.Build(model, new ErdDiagram());
        var diagram = new ErdDiagram { Tables = first.Placements() };
        diagram.Tables[0].X += 500;
        model.Tables.Add(new ErdTable { Schema = "public", Name = "zz_new", Columns = [new ErdColumn { Name = "id", Type = "int" }] });
        var second = ErdScene.Build(model, diagram); // a reload: placements from the file
        Assert.Equal(diagram.Tables[0].X, second.Find(diagram.Tables[0].Table)!.X);
        var added = second.Find("public.zz_new")!;
        Assert.DoesNotContain(second.Nodes, n => n != added && n.Bounds.Intersects(added.Bounds));
    }

    // ---- The diagram file ----

    [Fact]
    public void Diagram_file_is_pinned_lf_sorted_and_round_trips()
    {
        WorkspaceStore.Create(_dir, "W");
        var store = new WorkspaceStore(_dir);
        var diagram = new ErdDiagram
        {
            Id = Guid.Parse("11111111-2222-3333-4444-555555555555"), Name = "Shop", ConnectionId = Guid.Parse("66666666-2222-3333-4444-555555555555"),
            Database = "shop", Schemas = ["public"],
            Tables = [new() { Table = "public.orders", X = 300, Y = 40, Collapsed = true }, new() { Table = "public.customer", X = 0, Y = 0, Color = "green" }],
            Notes = [new() { Id = Guid.Parse("00000000-0000-0000-0000-000000000002"), X = 10, Y = 400, Text = "Orders\nare kept 7 years" }],
            Areas = [new() { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), X = -20, Y = -40, Width = 700, Height = 300, Title = "Sales", Color = "blue" }],
            Model = new ErdModel
            {
                Tables =
                [
                    new ErdTable
                    {
                        Schema = "public", Name = "orders", Was = "orders",
                        Columns = [new() { Name = "id", Type = "uuid", PrimaryKey = true, NotNull = true, Default = "gen_random_uuid()", Was = "id" }, new() { Name = "customer_id", Type = "integer" }],
                        ForeignKeys = [new() { Name = "fk_orders_customer_id", Columns = ["customer_id"], RefSchema = "public", RefTable = "customer", RefColumns = ["id"], OnDelete = ErdFkAction.Cascade }],
                        Indexes = [new() { Name = "ix_orders_customer_id", Columns = ["customer_id"] }],
                        Checks = [],
                    },
                ],
            },
        };
        store.Save(diagram, store.DatabasesPath);
        Assert.Equal(Path.Combine(_dir, "databases", "Shop.erd.json"), diagram.Path);
        Assert.Equal("""
            {
              "id": "11111111-2222-3333-4444-555555555555",
              "connectionId": "66666666-2222-3333-4444-555555555555",
              "database": "shop",
              "engine": "Postgres",
              "schemas": [
                "public"
              ],
              "colorBy": "Schema",
              "snapToGrid": true,
              "tables": [
                {
                  "table": "public.customer",
                  "x": 0,
                  "y": 0,
                  "color": "green"
                },
                {
                  "table": "public.orders",
                  "x": 300,
                  "y": 40,
                  "collapsed": true
                }
              ],
              "notes": [
                {
                  "id": "00000000-0000-0000-0000-000000000002",
                  "x": 10,
                  "y": 400,
                  "width": 220,
                  "height": 120,
                  "text": "Orders\nare kept 7 years"
                }
              ],
              "areas": [
                {
                  "id": "00000000-0000-0000-0000-000000000001",
                  "x": -20,
                  "y": -40,
                  "width": 700,
                  "height": 300,
                  "title": "Sales",
                  "color": "blue"
                }
              ],
              "model": {
                "tables": [
                  {
                    "schema": "public",
                    "name": "orders",
                    "was": "orders",
                    "columns": [
                      {
                        "name": "id",
                        "type": "uuid",
                        "notNull": true,
                        "default": "gen_random_uuid()",
                        "primaryKey": true,
                        "was": "id"
                      },
                      {
                        "name": "customer_id",
                        "type": "integer"
                      }
                    ],
                    "foreignKeys": [
                      {
                        "name": "fk_orders_customer_id",
                        "columns": [
                          "customer_id"
                        ],
                        "refSchema": "public",
                        "refTable": "customer",
                        "refColumns": [
                          "id"
                        ],
                        "onDelete": "Cascade"
                      }
                    ],
                    "indexes": [
                      {
                        "name": "ix_orders_customer_id",
                        "columns": [
                          "customer_id"
                        ]
                      }
                    ],
                    "checks": []
                  }
                ]
              }
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(diagram.Path));
        Assert.DoesNotContain((byte)'\r', File.ReadAllBytes(diagram.Path));

        var written = File.GetLastWriteTimeUtc(diagram.Path);
        var hash = diagram.Hash;
        store.Save(diagram, store.DatabasesPath); // same bytes: not written again
        Assert.Equal((written, hash), (File.GetLastWriteTimeUtc(diagram.Path), diagram.Hash));

        var loaded = Assert.Single(store.LoadDatabases().AllDiagrams());
        Assert.Equal(("Shop", diagram.Id, hash), (loaded.Name, loaded.Id, loaded.Hash));
        Assert.Equal(File.ReadAllBytes(diagram.Path), WorkspaceStore.DiagramBytes(loaded));
    }

    // ---- Migrations: PostgreSQL text ----

    static ErdModel PgLive() => new()
    {
        Tables =
        [
            new ErdTable
            {
                Schema = "public", Name = "customer", PrimaryKeyName = "customer_pkey",
                Columns = [new() { Name = "id", Type = "integer", PrimaryKey = true, NotNull = true, Default = "nextval('customer_id_seq'::regclass)" }, new() { Name = "email", Type = "character varying(200)", NotNull = true, Unique = true, UniqueName = "customer_email_key" }, new() { Name = "fax", Type = "text" }],
            },
            new ErdTable
            {
                Schema = "public", Name = "orders", PrimaryKeyName = "orders_pkey",
                Columns = [new() { Name = "id", Type = "integer", PrimaryKey = true, NotNull = true }, new() { Name = "cust", Type = "integer" }, new() { Name = "total", Type = "numeric(10,2)" }],
                ForeignKeys = [new() { Name = "orders_cust_fkey", Columns = ["cust"], RefSchema = "public", RefTable = "customer", RefColumns = ["id"] }],
                Indexes = [new() { Name = "orders_cust", Columns = ["cust"] }],
                Checks = [new() { Name = "orders_total_check", Expression = "total >= (0)::numeric" }],
            },
            new ErdTable { Schema = "public", Name = "legacy", Columns = [new() { Name = "x", Type = "integer" }] },
        ],
    };

    [Fact]
    public void Postgres_migration_renames_alters_and_orders_statements()
    {
        var live = PgLive();
        var design = live.AsDesign();
        var customer = design.Find("public.customer")!;
        var orders = design.Find("public.orders")!;
        ErdOps.RenameTable(design, customer, "client");
        ErdOps.RenameColumn(design, orders, orders.Column("cust")!, "client_id", DbEngine.Postgres);
        orders.Column("total")!.Type = "numeric(12,2)";
        orders.Column("total")!.NotNull = true;
        orders.ForeignKeys[0].OnDelete = ErdFkAction.Cascade;
        ErdOps.DeleteColumn(design, customer, customer.Column("fax")!);
        customer.Column("email")!.Unique = false;
        ErdOps.DeleteTable(design, design.Find("public.legacy")!);
        var tag = new ErdTable { Schema = "sales", Name = "tag", Columns = [new() { Name = "label", Type = "text", NotNull = true }] };
        ErdOps.MakeUuidKey(design, tag, DbEngine.Postgres);
        design.Tables.Add(tag);
        var link = design.Find("public.orders")!;
        link.Columns.Add(new ErdColumn { Name = "tag_id", Type = "integer" });
        ErdOps.AddForeignKey(link, link.Column("tag_id")!, tag, tag.Column("id")!);
        link.Indexes.Add(new ErdIndex { Name = "", Columns = ["tag_id"] });
        customer.Comment = "People";

        var script = ErdSql.Migration(live, design, DbEngine.Postgres);
        Assert.Empty(script.Errors);
        var sql = script.Steps.Select(s => s.Sql).ToList();
        string[] expected =
        [
            "ALTER TABLE public.orders DROP CONSTRAINT orders_cust_fkey",
            "ALTER TABLE public.customer DROP CONSTRAINT customer_email_key",
            "DROP TABLE public.legacy",
            "ALTER TABLE public.customer RENAME TO client",
            "ALTER TABLE public.orders RENAME COLUMN cust TO client_id",
            "CREATE SCHEMA IF NOT EXISTS sales",
            "CREATE TABLE sales.tag (\n    id uuid NOT NULL DEFAULT gen_random_uuid(),\n    label text NOT NULL,\n    CONSTRAINT tag_pkey PRIMARY KEY (id)\n)",
            "ALTER TABLE public.client DROP COLUMN fax",
            "ALTER TABLE public.orders ALTER COLUMN total TYPE numeric(12,2) USING total::numeric(12,2)",
            "ALTER TABLE public.orders ALTER COLUMN total SET NOT NULL",
            "ALTER TABLE public.orders ADD COLUMN tag_id uuid",
            "CREATE INDEX ix_orders_tag_id ON public.orders (tag_id)",
            "ALTER TABLE public.orders ADD CONSTRAINT orders_cust_fkey FOREIGN KEY (client_id) REFERENCES public.client (id) ON DELETE CASCADE",
            "ALTER TABLE public.orders ADD CONSTRAINT fk_orders_tag_id FOREIGN KEY (tag_id) REFERENCES sales.tag (id)",
            "COMMENT ON TABLE public.client IS 'People'",
        ];
        Assert.Equal(expected, sql);
        Assert.Equal(["DROP TABLE public.legacy", "ALTER TABLE public.client DROP COLUMN fax"], script.Destructive.Select(s => s.Sql).Order().Reverse());
        var text = script.ToText();
        Assert.StartsWith("BEGIN;\n\n", text);
        Assert.EndsWith("COMMIT;\n", text);
        Assert.Contains("-- Drop table public.legacy (destructive)\nDROP TABLE public.legacy;", text);

        // Nothing designed: nothing to do.
        Assert.True(ErdSql.Migration(live, live.AsDesign(), DbEngine.Postgres).IsEmpty);
        // A dangling foreign key stops the script.
        var broken = live.AsDesign();
        broken.Find("public.orders")!.ForeignKeys[0].RefTable = "nowhere";
        Assert.Contains("nowhere", Assert.Single(ErdSql.Migration(live, broken, DbEngine.Postgres).Errors));
    }

    [Fact]
    public void A_key_that_changes_type_has_its_foreign_keys_dropped_and_added_again()
    {
        var live = PgLive();
        var design = live.AsDesign();
        design.Find("public.customer")!.Column("id")!.Type = "bigint";
        var sql = ErdSql.Migration(live, design, DbEngine.Postgres).Steps.Select(s => s.Sql).ToList();
        Assert.Equal(
        [
            "ALTER TABLE public.orders DROP CONSTRAINT orders_cust_fkey",
            "ALTER TABLE public.customer ALTER COLUMN id TYPE bigint USING id::bigint",
            "ALTER TABLE public.orders ADD CONSTRAINT orders_cust_fkey FOREIGN KEY (cust) REFERENCES public.customer (id)",
        ], sql);
    }

    [Fact]
    public void Drops_come_before_creates_that_reuse_the_name_and_identity_steps_run_in_a_valid_order()
    {
        var live = PgLive();
        var design = live.AsDesign();
        ErdOps.DeleteTable(design, design.Find("public.legacy")!);
        design.Tables.Add(new ErdTable { Schema = "public", Name = "legacy", Columns = [new() { Name = "y", Type = "text" }] });
        var customer = design.Find("public.customer")!;
        ErdOps.DeleteColumn(design, customer, customer.Column("fax")!);
        customer.Columns.Add(new ErdColumn { Name = "fax", Type = "integer" });
        var id = customer.Column("id")!;
        (id.Identity, id.Default) = (true, null); // serial → identity
        var total = design.Find("public.orders")!.Column("total")!;
        total.Identity = true; // a nullable column becomes an identity
        total.Type = "bigint";
        var sql = ErdSql.Migration(live, design, DbEngine.Postgres).Steps.Select(x => x.Sql).ToList();
        int At(string statement) => sql.IndexOf(statement) is var i and >= 0 ? i : throw new Xunit.Sdk.XunitException($"missing: {statement}\n{string.Join("\n", sql)}");
        Assert.True(At("DROP TABLE public.legacy") < At("CREATE TABLE public.legacy (\n    y text\n)"));
        Assert.True(At("ALTER TABLE public.customer DROP COLUMN fax") < At("ALTER TABLE public.customer ADD COLUMN fax integer"));
        Assert.True(At("ALTER TABLE public.customer ALTER COLUMN id DROP DEFAULT") < At("ALTER TABLE public.customer ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY"));
        Assert.True(At("ALTER TABLE public.orders ALTER COLUMN total TYPE bigint USING total::bigint") < At("ALTER TABLE public.orders ALTER COLUMN total SET NOT NULL"));
        Assert.True(At("ALTER TABLE public.orders ALTER COLUMN total SET NOT NULL") < At("ALTER TABLE public.orders ALTER COLUMN total ADD GENERATED BY DEFAULT AS IDENTITY"));
    }

    [Fact]
    public void Type_names_compare_as_postgres_reads_them()
    {
        Assert.Equal("integer", ErdTypes.Normalize("int4", DbEngine.Postgres));
        Assert.Equal("character varying(20)", ErdTypes.Normalize("VARCHAR( 20 )", DbEngine.Postgres));
        Assert.Equal("timestamp with time zone", ErdTypes.Normalize("timestamptz", DbEngine.Postgres));
        Assert.Equal("timestamp(3) with time zone", ErdTypes.Normalize("timestamptz(3)", DbEngine.Postgres));
        Assert.Equal("integer[]", ErdTypes.Normalize("int[]", DbEngine.Postgres));
        Assert.Equal("numeric(10,2)", ErdTypes.Normalize("decimal(10, 2)", DbEngine.Postgres));
        Assert.True(ErdTypes.Same("serial", "integer", DbEngine.Postgres));
        Assert.True(ErdTypes.Same("text", "TEXT", DbEngine.Sqlite));
    }

    [Fact]
    public void Model_first_creates_tables_then_foreign_keys_for_both_engines()
    {
        var model = new ErdModel();
        var a = new ErdTable { Schema = "public", Name = "author", Columns = [new() { Name = "name", Type = "text", NotNull = true, Unique = true }] };
        var b = new ErdTable { Schema = "public", Name = "book", Columns = [new() { Name = "id", Type = "bigint", PrimaryKey = true, Identity = true }, new() { Name = "author_id", Type = "text" }] };
        model.Tables.AddRange([a, b]);
        ErdOps.MakeUuidKey(model, a, DbEngine.Postgres);
        ErdOps.AddForeignKey(b, b.Column("author_id")!, a, a.Column("id")!);
        Assert.Equal("uuid", b.Column("author_id")!.Type); // a reference takes the uuid key's type

        var pg = ErdSql.Create(model, DbEngine.Postgres).ToText(transaction: false);
        Assert.Contains("CREATE TABLE public.author (\n    id uuid NOT NULL DEFAULT gen_random_uuid(),\n    name text NOT NULL,\n    CONSTRAINT author_pkey PRIMARY KEY (id),\n    CONSTRAINT author_name_key UNIQUE (name)\n);", pg);
        Assert.Contains("id bigint GENERATED BY DEFAULT AS IDENTITY NOT NULL", pg);
        Assert.True(pg.IndexOf("ADD CONSTRAINT fk_book_author_id", StringComparison.Ordinal) > pg.IndexOf("CREATE TABLE public.book", StringComparison.Ordinal));

        // Only the selection, without foreign keys that leave it.
        var onlyBook = ErdSql.Create(model, DbEngine.Postgres, [b]).ToText(transaction: false);
        Assert.DoesNotContain("author (", onlyBook);
        Assert.DoesNotContain("FOREIGN KEY", onlyBook);
    }

    // ---- Migrations applied on SQLite ----

    [Fact]
    public async Task Sqlite_migration_rebuilds_renames_and_keeps_rows_views_and_triggers()
    {
        await using var c = await Sqlite(Shop);
        var live = await ErdReader.ReadAsync(DbEngine.Sqlite, c, null, Ct);
        var design = live.AsDesign();
        var customer = design.Find("customer")!;
        var orders = design.Find("orders")!;
        ErdOps.RenameTable(design, customer, "client");
        ErdOps.RenameColumn(design, orders, orders.Column("note")!, "remark", DbEngine.Sqlite);
        orders.Columns.Add(new ErdColumn { Name = "channel", Type = "TEXT", Default = "'web'" }); // simple: ALTER TABLE ADD COLUMN
        ErdOps.DeleteColumn(design, customer, customer.Column("name")!); // rebuild
        orders.ForeignKeys[0].OnDelete = ErdFkAction.Restrict; // rebuild
        orders.Column("total")!.NotNull = true;
        orders.Indexes.Add(new ErdIndex { Name = "orders_total", Columns = ["total"] });

        var script = ErdSql.Migration(live, design, DbEngine.Sqlite);
        Assert.Empty(script.Errors);
        Assert.True(script.ForeignKeysOff);
        var text = script.ToText();
        output.WriteLine(text);
        Assert.StartsWith("PRAGMA foreign_keys = OFF;\nBEGIN;", text);
        Assert.Contains("ALTER TABLE customer RENAME TO client", text);
        Assert.Contains("ALTER TABLE orders RENAME COLUMN note TO remark", text);
        Assert.Contains("INSERT INTO _pf_new_client (id, email) SELECT id, email FROM client", text);
        Assert.Contains("PRAGMA foreign_key_check;\nCOMMIT;\nPRAGMA foreign_keys = ON;", text);
        Assert.Single(script.Destructive); // the rebuild that drops customer.name

        await ErdMigrator.ApplyAsync(c, script, Ct);

        var after = await ErdReader.ReadAsync(DbEngine.Sqlite, c, null, Ct);
        Assert.Equal(["id", "email"], after.Find("client")!.Columns.Select(x => x.Name));
        Assert.True(after.Find("client")!.Column("id")!.Identity); // AUTOINCREMENT kept
        Assert.Single(after.Find("client")!.Checks);
        var o = after.Find("orders")!;
        Assert.Equal(["id", "customer_id", "total", "remark", "channel"], o.Columns.Select(x => x.Name));
        Assert.Equal(("client", ErdFkAction.Restrict), (o.ForeignKeys[0].RefTable, o.ForeignKeys[0].OnDelete));
        Assert.Equal(["orders_customer", "orders_total"], o.Indexes.Select(i => i.Name).Order());
        Assert.Single(o.Triggers);
        Assert.Equal("employee", Assert.Single(after.Find("employee")!.ForeignKeys).RefTable);
        Assert.Equal(2L, await Scalar(c, "select count(*) from orders where channel = 'web'"));
        Assert.Equal("second", await Scalar(c, "select remark from big"));
        Assert.Equal(1L, await Scalar(c, "pragma foreign_keys"));
        Assert.True(ErdSql.Migration(after, design, DbEngine.Sqlite) is { IsEmpty: true } || ErdSql.Migration(after, after.AsDesign(), DbEngine.Sqlite).IsEmpty);
    }

    [Fact]
    public async Task Sqlite_drops_related_tables_with_rows_and_a_reloaded_design_keeps_unique_constraints()
    {
        await using var c = await Sqlite(Shop + "create table pair (a integer, b integer, unique (a, b)); insert into pair values (1, 2);");
        var live = await ErdReader.ReadAsync(DbEngine.Sqlite, c, null, Ct);
        var design = live.AsDesign();
        foreach (var name in new[] { "customer", "orders", "big" }.Where(n => design.Find(n) is { IsView: false }))
            ErdOps.DeleteTable(design, design.Find(name)!);
        // Through the file and back, as after a restart: the pair's UNIQUE (a, b) stays a constraint, so pair is left alone.
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<ErdDiagram>(WorkspaceStore.DiagramBytes(new ErdDiagram { Model = design }), WorkspaceStore.Json)!.Model!;
        Assert.True(Assert.Single(reloaded.Find("pair")!.Indexes).IsConstraint);
        var script = ErdSql.Migration(live, reloaded, DbEngine.Sqlite);
        Assert.Empty(script.Errors);
        Assert.DoesNotContain(script.Steps, x => x.Sql.Contains("_pf_new_pair") || x.Sql.Contains("sqlite_autoindex"));
        Assert.Equal(2, script.Destructive.Count());
        await ErdMigrator.ApplyAsync(c, script, Ct);
        var after = await ErdReader.ReadAsync(DbEngine.Sqlite, c, null, Ct);
        Assert.Null(after.Find("customer"));
        Assert.Null(after.Find("orders"));
        Assert.Equal(1L, await Scalar(c, "select count(*) from pair"));
    }

    [Fact]
    public async Task Failed_migration_rolls_back_everything()
    {
        await using var c = await Sqlite(Shop);
        var live = await ErdReader.ReadAsync(DbEngine.Sqlite, c, null, Ct);
        var design = live.AsDesign();
        ErdOps.RenameTable(design, design.Find("line")!, "order_line");
        var orders = design.Find("orders")!;
        orders.Columns.Add(new ErdColumn { Name = "required", Type = "TEXT", NotNull = true }); // existing rows have no value: the copy fails
        var script = ErdSql.Migration(live, design, DbEngine.Sqlite);
        var ex = await Assert.ThrowsAsync<ErdMigrationException>(() => ErdMigrator.ApplyAsync(c, script, Ct));
        Assert.Contains("NOT NULL", ex.Message, StringComparison.OrdinalIgnoreCase);
        var after = await ErdReader.ReadAsync(DbEngine.Sqlite, c, null, Ct);
        Assert.NotNull(after.Find("line")); // the rename before the failure was rolled back too
        Assert.Null(after.Find("orders")!.Column("required"));
        Assert.Equal(2L, await Scalar(c, "select count(*) from orders"));
        Assert.Equal(1L, await Scalar(c, "pragma foreign_keys"));
    }

    [Theory]
    [InlineData(SqliteUuidStorage.Text)]
    [InlineData(SqliteUuidStorage.Blob)]
    public async Task Sqlite_uuid_keys_generate_valid_ids_and_check_their_shape(SqliteUuidStorage storage)
    {
        await using var c = await Sqlite("create table seed (x integer);");
        var model = new ErdModel();
        var tag = new ErdTable { Schema = "main", Name = "tag", Columns = [new() { Name = "label", Type = "TEXT" }] };
        var post = new ErdTable { Schema = "main", Name = "post", Columns = [new() { Name = "id", Type = "INTEGER", PrimaryKey = true }, new() { Name = "tag_id", Type = "INTEGER" }] };
        model.Tables.AddRange([tag, post]);
        ErdOps.AddForeignKey(post, post.Column("tag_id")!, tag, ErdOps.MakeUuidKey(model, tag, DbEngine.Sqlite, storage));
        Assert.Equal(storage == SqliteUuidStorage.Text ? "TEXT" : "BLOB", post.Column("tag_id")!.Type);
        var live = await ErdReader.ReadAsync(DbEngine.Sqlite, c, null, Ct);
        var design = live.AsDesign();
        design.Tables.AddRange(model.Tables);
        await ErdMigrator.ApplyAsync(c, ErdSql.Migration(live, design, DbEngine.Sqlite), Ct);

        await Exec(c, "insert into tag (label) values ('a'), ('b')");
        if (storage == SqliteUuidStorage.Text)
        {
            var id = (string)(await Scalar(c, "select id from tag limit 1"))!;
            Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", id);
            Assert.True(Guid.TryParse(id, out _));
            await Assert.ThrowsAsync<SqliteException>(() => Exec(c, "insert into tag (id, label) values ('nope', 'x')"));
        }
        else
        {
            Assert.Equal(16L, await Scalar(c, "select length(id) from tag limit 1"));
            await Assert.ThrowsAsync<SqliteException>(() => Exec(c, "insert into tag (id, label) values (x'00', 'x')"));
        }
        Assert.Equal(2L, await Scalar(c, "select count(distinct id) from tag"));
        await Exec(c, "insert into post (tag_id) select id from tag");
        await Assert.ThrowsAsync<SqliteException>(() => Exec(c, "insert into post (tag_id) values ('00000000-0000-4000-8000-000000000000')"));
    }

    // ---- Export ----

    [Fact]
    public void Svg_export_draws_visible_tables_relationships_and_notes()
    {
        var model = Generated(12);
        var diagram = new ErdDiagram { HiddenSchemas = ["audit"], Notes = [new ErdNote { Text = "Hello <world>" }] };
        var scene = ErdScene.Build(model, diagram);
        var colors = new ErdSvgColors("#ffffff", "#fafafa", "#cccccc", "#111111", "#666666", "#888888", "#fff7c0",
            new Dictionary<string, string> { ["blue"] = "#3366ff" }, ["#3366ff", "#22aa66"]);
        var svg = ErdSvg.Write(scene, diagram, colors);
        Assert.StartsWith("<svg xmlns=\"http://www.w3.org/2000/svg\"", svg);
        Assert.Contains(">table_001<", svg);
        Assert.DoesNotContain(">table_000<", svg); // the audit schema is hidden
        Assert.Contains("Hello &lt;world&gt;", svg);
        Assert.Contains("<polyline", svg);
        System.Xml.Linq.XDocument.Parse(svg); // well-formed
    }
}

/// <summary>Reverse engineering and an applied migration against a real PostgreSQL (skipped without Docker).</summary>
public sealed class ErdPostgresTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    async Task<DbConnection> Open()
    {
        Assert.SkipWhen(db.Unavailable is not null, db.Unavailable ?? "");
        return await SqlEngines.Postgres.OpenAsync(db.Target, null, Ct);
    }

    static async Task Exec(DbConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public async Task Reads_designs_and_applies_a_migration_in_one_transaction()
    {
        await using var c = await Open();
        await Exec(c, """
            drop schema if exists erd cascade;
            create schema erd;
            create table erd.team (id serial primary key, name varchar(80) not null unique, motto text);
            create table erd.player (id bigint generated by default as identity primary key, team_id int references erd.team(id) on delete cascade,
                                     shirt int check (shirt between 1 and 99), mentor bigint references erd.player(id));
            create table erd.match (home int, away int, played date, primary key (home, away, played));
            create table erd.goal (home int, away int, played date, minute int, foreign key (home, away, played) references erd.match);
            create index player_team on erd.player (team_id);
            comment on table erd.team is 'Clubs';
            insert into erd.team (name) values ('Reds'), ('Blues');
            insert into erd.player (team_id, shirt) values (1, 9), (2, 10);
            """);
        var live = await ErdReader.ReadAsync(DbEngine.Postgres, c, ["erd"], Ct);
        Assert.Equal(["erd.goal", "erd.match", "erd.player", "erd.team"], live.Tables.Select(t => t.Key).Order());
        var team = live.Find("erd.team")!;
        Assert.Equal(("Clubs", "team_pkey", true), (team.Comment, team.PrimaryKeyName, team.Column("name")!.Unique));
        Assert.Equal("character varying(80)", team.Column("name")!.Type);
        var player = live.Find("erd.player")!;
        Assert.True(player.Column("id")!.Identity);
        Assert.Contains(player.ForeignKeys, f => f is { RefTable: "player", RefColumns: ["id"] });
        Assert.Contains(player.ForeignKeys, f => f is { RefTable: "team", OnDelete: ErdFkAction.Cascade });
        Assert.Contains("shirt >= 1", Assert.Single(player.Checks).Expression);
        Assert.Equal("player_team", Assert.Single(player.Indexes).Name);
        Assert.Equal(["home", "away", "played"], Assert.Single(live.Find("erd.goal")!.ForeignKeys).RefColumns);
        Assert.True(ErdSql.Migration(live, live.AsDesign(), DbEngine.Postgres).IsEmpty);

        var design = live.AsDesign();
        var t = design.Find("erd.team")!;
        ErdOps.RenameTable(design, t, "club");
        ErdOps.RenameColumn(design, t, t.Column("motto")!, "slogan", DbEngine.Postgres);
        t.Column("name")!.Type = "varchar(120)";
        var p = design.Find("erd.player")!;
        ErdOps.DeleteColumn(design, p, p.Column("shirt")!);
        p.ForeignKeys.Find(f => f.RefTable == "club")!.OnDelete = ErdFkAction.SetNull;
        var sponsor = new ErdTable { Schema = "erd", Name = "sponsor", Columns = [new() { Name = "brand", Type = "text", NotNull = true }] };
        design.Tables.Add(sponsor);
        ErdOps.MakeUuidKey(design, sponsor, DbEngine.Postgres);
        t.Columns.Add(new ErdColumn { Name = "sponsor_id", Type = "integer" });
        ErdOps.AddForeignKey(t, t.Column("sponsor_id")!, sponsor, sponsor.Column("id")!);
        var script = ErdSql.Migration(live, design, DbEngine.Postgres);
        Assert.Empty(script.Errors);
        await ErdMigrator.ApplyAsync(c, script, Ct);

        var after = await ErdReader.ReadAsync(DbEngine.Postgres, c, ["erd"], Ct);
        var club = after.Find("erd.club")!;
        Assert.Equal(["id", "name", "slogan", "sponsor_id"], club.Columns.Select(x => x.Name));
        Assert.Equal(("character varying(120)", "uuid"), (club.Column("name")!.Type, club.Column("sponsor_id")!.Type));
        Assert.Equal("gen_random_uuid()", after.Find("erd.sponsor")!.Column("id")!.Default);
        Assert.Contains(after.Find("erd.player")!.ForeignKeys, f => f is { RefTable: "club", OnDelete: ErdFkAction.SetNull });
        Assert.Null(after.Find("erd.player")!.Column("shirt"));
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "select count(*) from erd.player";
            Assert.Equal(2L, await cmd.ExecuteScalarAsync(Ct));
        }
        Assert.True(ErdSql.Migration(after, after.AsDesign(), DbEngine.Postgres).IsEmpty);

        // A failing step rolls back the steps before it.
        var bad = after.AsDesign();
        ErdOps.RenameTable(bad, bad.Find("erd.club")!, "renamed_then_failed");
        bad.Find("erd.sponsor")!.Column("brand")!.Default = "no_such_function()";
        var ex = await Assert.ThrowsAsync<ErdMigrationException>(() => ErdMigrator.ApplyAsync(c, ErdSql.Migration(after, bad, DbEngine.Postgres), Ct));
        Assert.Contains("no_such_function", ex.Message);
        Assert.NotNull((await ErdReader.ReadAsync(DbEngine.Postgres, c, ["erd"], Ct)).Find("erd.club"));
    }
}
