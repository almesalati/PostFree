using System.Data.Common;
using System.Globalization;
using System.Text;
using Npgsql;
using static PostFree.Core.Sql.SqlEngines;

namespace PostFree.Core.Sql;

/// <summary>PostgreSQL through Npgsql: metadata from pg_catalog, DDL rebuilt from the catalog, EXPLAIN (FORMAT JSON), the server dashboard.</summary>
public sealed class PostgresEngine : ISqlEngine
{
    public DbEngine Kind => DbEngine.Postgres;

    public IReadOnlyList<DbObjectKind> SchemaFolders { get; } =
    [
        DbObjectKind.Table, DbObjectKind.View, DbObjectKind.MaterializedView, DbObjectKind.Function, DbObjectKind.Sequence,
        DbObjectKind.Index, DbObjectKind.Trigger, DbObjectKind.Type,
    ];

    /// <summary>Not user schemas: hidden in the explorer and autocomplete.</summary>
    const string SystemSchemas = "n.nspname not in ('pg_catalog', 'information_schema') and n.nspname not like 'pg\\_toast%' and n.nspname not like 'pg\\_temp%'";

    public static string ConnectionString(SqlTarget t, string? database)
    {
        var b = new NpgsqlConnectionStringBuilder();
        if (!string.IsNullOrWhiteSpace(t.Options)) b.ConnectionString = t.Options; // extra keywords first: the fields below win
        b.Host = string.IsNullOrWhiteSpace(t.Host) ? "localhost" : t.Host;
        b.Port = t.Port ?? 5432;
        b.Database = database ?? (string.IsNullOrWhiteSpace(t.Database) ? "postgres" : t.Database);
        if (!string.IsNullOrEmpty(t.Username)) b.Username = t.Username;
        if (t.Password is not null) b.Password = t.Password;
        b.SslMode = (t.SslMode ?? DbSslMode.Prefer) switch
        {
            DbSslMode.Disable => SslMode.Disable,
            DbSslMode.Allow => SslMode.Allow,
            DbSslMode.Require => SslMode.Require,
            DbSslMode.VerifyCA => SslMode.VerifyCA,
            DbSslMode.VerifyFull => SslMode.VerifyFull,
            _ => SslMode.Prefer,
        };
        var s = t.Effective;
        b.Timeout = s.ConnectTimeoutSeconds;
        if (s.KeepAliveSeconds > 0) b.KeepAlive = s.KeepAliveSeconds;
        if (s.ApplicationName.Length > 0) b.ApplicationName = s.ApplicationName;
        if (s.SearchPath.Length > 0) b.SearchPath = s.SearchPath;
        if (s.RootCertificate.Length > 0) b.RootCertificate = s.RootCertificate;
        if (s.ClientCertificate.Length > 0) b.SslCertificate = s.ClientCertificate;
        if (s.ClientKey.Length > 0) b.SslKey = s.ClientKey;
        if (!string.IsNullOrEmpty(t.SslKeyPassphrase)) b.SslPassword = t.SslKeyPassphrase;
        b.Pooling = s.PoolingEnabled;
        b.MinPoolSize = s.MinPoolSize;
        b.MaxPoolSize = Math.Max(s.MaxPoolSize, Math.Max(1, s.MinPoolSize));
        if (s.ConnectionLifetimeSeconds > 0) b.ConnectionLifetime = s.ConnectionLifetimeSeconds;
        if (string.IsNullOrEmpty(b.ApplicationName)) b.ApplicationName = "PostFree";
        if (t.ReadOnly) b.Options = ((b.Options ?? "") + " -c default_transaction_read_only=on").Trim();
        return b.ConnectionString;
    }

    public async Task<DbConnection> OpenAsync(SqlTarget target, string? database, CancellationToken ct)
    {
        var c = new NpgsqlConnection(ConnectionString(target, database));
        try { await c.OpenAsync(ct).ConfigureAwait(false); }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return c;
    }

    public IDisposable OnNotice(DbConnection connection, Action<string> notice)
    {
        var c = (NpgsqlConnection)connection;
        void Handler(object? s, NpgsqlNoticeEventArgs e) => notice($"{e.Notice.Severity}: {e.Notice.MessageText}");
        c.Notice += Handler;
        return new Unsubscribe(() => c.Notice -= Handler);
    }

    sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    public string Quote(string identifier) => SqlText.QuotePostgres(identifier);

    public string Qualified(DbObject obj) => obj.Schema is { Length: > 0 } s ? Quote(s) + "." + Quote(obj.Name) : Quote(obj.Name);

    public async Task<IReadOnlyList<string>> DatabasesAsync(DbConnection connection, CancellationToken ct) =>
        [.. (await RowsAsync(connection, "select datname from pg_database where not datistemplate and datallowconn order by datname", ct).ConfigureAwait(false)).Select(r => S(r[0]))];

    public async Task<IReadOnlyList<string>> SchemasAsync(DbConnection connection, CancellationToken ct) =>
        [.. (await RowsAsync(connection, $"select n.nspname from pg_namespace n where {SystemSchemas} order by n.nspname = 'public' desc, n.nspname", ct).ConfigureAwait(false)).Select(r => S(r[0]))];

    public async Task<IReadOnlyList<DbObject>> ObjectsAsync(DbConnection connection, string schema, DbObjectKind kind, CancellationToken ct)
    {
        string? relkinds = kind switch
        {
            DbObjectKind.Table => "'r','p','f'",
            DbObjectKind.View => "'v'",
            DbObjectKind.MaterializedView => "'m'",
            DbObjectKind.Sequence => "'S'",
            _ => null,
        };
        var sql = relkinds is not null
            ? $"select c.relname, null, null from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = @s and c.relkind in ({relkinds}) order by 1"
            : kind switch
            {
                DbObjectKind.Function => "select p.proname, null, pg_get_function_identity_arguments(p.oid) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = @s order by 1, 3",
                DbObjectKind.Index => "select ic.relname, tc.relname, null from pg_index i join pg_class ic on ic.oid = i.indexrelid join pg_class tc on tc.oid = i.indrelid join pg_namespace n on n.oid = ic.relnamespace where n.nspname = @s order by 1",
                DbObjectKind.Trigger => "select t.tgname, c.relname, null from pg_trigger t join pg_class c on c.oid = t.tgrelid join pg_namespace n on n.oid = c.relnamespace where not t.tgisinternal and n.nspname = @s order by 1",
                // Enums, composites (not a table's row type), domains and ranges.
                DbObjectKind.Type => "select t.typname, null, t.typtype::text from pg_type t join pg_namespace n on n.oid = t.typnamespace where n.nspname = @s and t.typtype in ('e','c','d','r') and (t.typtype <> 'c' or (select c.relkind from pg_class c where c.oid = t.typrelid) = 'c') order by 1",
                _ => throw new NotSupportedException(kind.ToString()),
            };
        var rows = await RowsAsync(connection, sql, ct, ("s", schema)).ConfigureAwait(false);
        return [.. rows.Select(r => new DbObject(kind, S(r[0]), schema, r[1] as string, r[2] as string))];
    }

    const string ColumnsSql = """
        select a.attname, format_type(a.atttypid, a.atttypmod), not a.attnotnull, pg_get_expr(d.adbin, d.adrelid),
               coalesce(a.attnum = any(pk.conkey), false), col_description(a.attrelid, a.attnum)
        from pg_attribute a
        left join pg_attrdef d on d.adrelid = a.attrelid and d.adnum = a.attnum
        left join pg_constraint pk on pk.conrelid = a.attrelid and pk.contype = 'p'
        where a.attrelid = to_regclass(@t) and a.attnum > 0 and not a.attisdropped
        order by a.attnum
        """;

    public async Task<IReadOnlyList<DbColumn>> ColumnsAsync(DbConnection connection, DbObject table, CancellationToken ct)
    {
        var rows = await RowsAsync(connection, ColumnsSql, ct, ("t", Qualified(table))).ConfigureAwait(false);
        return [.. rows.Select(r => new DbColumn(S(r[0]), S(r[1]), r[2] is true, r[3] as string, r[4] is true, r[5] as string))];
    }

    public async Task<SqlSchema> SchemaAsync(DbConnection connection, CancellationToken ct)
    {
        var schemas = await SchemasAsync(connection, ct).ConfigureAwait(false);
        var cols = await RowsAsync(connection, $"""
            select n.nspname, c.relname, c.relkind in ('v','m'), a.attname, format_type(a.atttypid, a.atttypmod)
            from pg_class c join pg_namespace n on n.oid = c.relnamespace
            join pg_attribute a on a.attrelid = c.oid and a.attnum > 0 and not a.attisdropped
            where c.relkind in ('r','p','f','v','m') and {SystemSchemas}
            order by n.nspname, c.relname, a.attnum
            """, ct).ConfigureAwait(false);
        List<SqlTable> tables = [];
        foreach (var g in cols.GroupBy(r => (S(r[0]), S(r[1]))))
            tables.Add(new(g.Key.Item1, g.Key.Item2, g.First()[2] is true, [.. g.Select(r => new DbColumn(S(r[3]), S(r[4]), true, null, false))]));
        var funcs = await RowsAsync(connection, $"""
            select n.nspname, p.proname, pg_get_function_identity_arguments(p.oid)
            from pg_proc p join pg_namespace n on n.oid = p.pronamespace where {SystemSchemas} order by 1, 2
            """, ct).ConfigureAwait(false);
        return new(DbEngine.Postgres, schemas, tables, [.. funcs.Select(r => new SqlFunction(S(r[0]), S(r[1]), S(r[2])))]);
    }

    public async Task<DbObjectDetails> DescribeAsync(DbConnection connection, DbObject obj, CancellationToken ct)
    {
        List<(string, string)> facts = [("Kind", KindName(obj.Kind)), ("Schema", obj.Schema ?? "")];
        IReadOnlyList<DbColumn> columns = [];
        List<DbConstraint> constraints = [];
        List<DbIndex> indexes = [];
        var name = Qualified(obj);
        if (obj.Kind is DbObjectKind.Table or DbObjectKind.View or DbObjectKind.MaterializedView or DbObjectKind.Sequence)
        {
            columns = obj.Kind == DbObjectKind.Sequence ? [] : await ColumnsAsync(connection, obj, ct).ConfigureAwait(false);
            var info = (await RowsAsync(connection, """
                select pg_get_userbyid(c.relowner), c.reltuples::bigint, pg_total_relation_size(c.oid), pg_relation_size(c.oid),
                       obj_description(c.oid, 'pg_class'), coalesce(t.spcname, 'default'), array_to_string(c.reloptions, ', ')
                from pg_class c left join pg_tablespace t on t.oid = c.reltablespace where c.oid = to_regclass(@t)
                """, ct, ("t", name)).ConfigureAwait(false)).FirstOrDefault();
            if (info is not null)
            {
                facts.Add(("Owner", S(info[0])));
                if (obj.Kind != DbObjectKind.View)
                {
                    facts.Add(("Rows (estimate)", info[1] is long n && n >= 0 ? n.ToString("N0", CultureInfo.CurrentCulture) : "unknown (never analyzed)"));
                    facts.Add(("Total size", Bytes(info[2])));
                    facts.Add(("Table size", Bytes(info[3])));
                }
                if (info[4] is string comment) facts.Add(("Comment", comment));
                facts.Add(("Tablespace", S(info[5])));
                if (info[6] is string { Length: > 0 } options) facts.Add(("Options", options));
            }
            foreach (var r in await RowsAsync(connection, """
                select conname, case contype when 'p' then 'Primary key' when 'f' then 'Foreign key' when 'u' then 'Unique' when 'c' then 'Check' when 'x' then 'Exclusion' else contype::text end,
                       pg_get_constraintdef(oid)
                from pg_constraint where conrelid = to_regclass(@t) order by contype, conname
                """, ct, ("t", name)).ConfigureAwait(false))
                constraints.Add(new(S(r[0]), S(r[1]), S(r[2])));
            foreach (var r in await RowsAsync(connection, """
                select ic.relname, pg_get_indexdef(i.indexrelid) from pg_index i join pg_class ic on ic.oid = i.indexrelid
                where i.indrelid = to_regclass(@t) order by 1
                """, ct, ("t", name)).ConfigureAwait(false))
                indexes.Add(new(S(r[0]), S(r[1])));
        }
        else
        {
            var owner = obj.Kind switch
            {
                DbObjectKind.Function => "select pg_get_userbyid(p.proowner), obj_description(p.oid, 'pg_proc') from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = @s and p.proname = @n limit 1",
                DbObjectKind.Type => "select pg_get_userbyid(t.typowner), obj_description(t.oid, 'pg_type') from pg_type t join pg_namespace n on n.oid = t.typnamespace where n.nspname = @s and t.typname = @n",
                DbObjectKind.Schema => "select pg_get_userbyid(n.nspowner), obj_description(n.oid, 'pg_namespace') from pg_namespace n where n.nspname = @n and @s = @s",
                DbObjectKind.Index => "select pg_get_userbyid(c.relowner), obj_description(c.oid, 'pg_class') from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = @s and c.relname = @n",
                _ => null,
            };
            if (owner is not null && (await RowsAsync(connection, owner, ct, ("s", obj.Schema ?? ""), ("n", obj.Name)).ConfigureAwait(false)).FirstOrDefault() is { } r)
            {
                facts.Add(("Owner", S(r[0])));
                if (r[1] is string comment) facts.Add(("Comment", comment));
            }
            if (obj.Table is { } table) facts.Add(("Table", table));
            if (obj.Detail is { Length: > 0 } args && obj.Kind == DbObjectKind.Function) facts.Add(("Arguments", args));
        }
        return new(obj, columns, constraints, indexes, facts);
    }

    static string Bytes(object? v) => v is long b ? b switch
    {
        >= 1L << 30 => (b / (double)(1L << 30)).ToString("0.0 'GB'", CultureInfo.CurrentCulture),
        >= 1L << 20 => (b / (double)(1L << 20)).ToString("0.0 'MB'", CultureInfo.CurrentCulture),
        >= 1L << 10 => (b / (double)(1L << 10)).ToString("0 'KB'", CultureInfo.CurrentCulture),
        _ => b.ToString(CultureInfo.CurrentCulture) + " bytes",
    } : "";

    public async Task<string> DdlAsync(DbConnection connection, DbObject obj, CancellationToken ct)
    {
        var name = Qualified(obj);
        switch (obj.Kind)
        {
            case DbObjectKind.Table: return await TableDdlAsync(connection, obj, ct).ConfigureAwait(false);
            case DbObjectKind.View:
                return $"CREATE OR REPLACE VIEW {name} AS\n{S(await ScalarAsync(connection, "select pg_get_viewdef(to_regclass(@t), true)", ct, ("t", name)).ConfigureAwait(false)).TrimEnd()}";
            case DbObjectKind.MaterializedView:
                return $"CREATE MATERIALIZED VIEW {name} AS\n{S(await ScalarAsync(connection, "select pg_get_viewdef(to_regclass(@t), true)", ct, ("t", name)).ConfigureAwait(false)).TrimEnd()}";
            case DbObjectKind.Function:
                return S(await ScalarAsync(connection, "select pg_get_functiondef(p.oid) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = @s and p.proname = @n and pg_get_function_identity_arguments(p.oid) = @a limit 1",
                    ct, ("s", obj.Schema), ("n", obj.Name), ("a", obj.Detail ?? "")).ConfigureAwait(false)).TrimEnd() + ";";
            case DbObjectKind.Index:
                return S(await ScalarAsync(connection, "select pg_get_indexdef(to_regclass(@t))", ct, ("t", name)).ConfigureAwait(false)) + ";";
            case DbObjectKind.Trigger:
                return S(await ScalarAsync(connection, "select pg_get_triggerdef(t.oid, true) from pg_trigger t join pg_class c on c.oid = t.tgrelid join pg_namespace n on n.oid = c.relnamespace where n.nspname = @s and t.tgname = @n and c.relname = @t",
                    ct, ("s", obj.Schema), ("n", obj.Name), ("t", obj.Table ?? "")).ConfigureAwait(false)) + ";";
            case DbObjectKind.Sequence:
                var seq = (await RowsAsync(connection, "select data_type::text, start_value, increment_by, min_value, max_value, cache_size, cycle from pg_sequences where schemaname = @s and sequencename = @n",
                    ct, ("s", obj.Schema), ("n", obj.Name)).ConfigureAwait(false)).FirstOrDefault();
                return seq is null ? $"CREATE SEQUENCE {name};"
                    : $"CREATE SEQUENCE {name}\n    AS {S(seq[0])}\n    START WITH {S(seq[1])}\n    INCREMENT BY {S(seq[2])}\n    MINVALUE {S(seq[3])}\n    MAXVALUE {S(seq[4])}\n    CACHE {S(seq[5])}{(seq[6] is true ? "\n    CYCLE" : "")};";
            case DbObjectKind.Type: return await TypeDdlAsync(connection, obj, name, ct).ConfigureAwait(false);
            case DbObjectKind.Schema: return $"CREATE SCHEMA {Quote(obj.Name)};";
            case DbObjectKind.Database: return $"CREATE DATABASE {Quote(obj.Name)};";
            default: return $"-- No DDL for {KindName(obj.Kind)}";
        }
    }

    async Task<string> TableDdlAsync(DbConnection connection, DbObject obj, CancellationToken ct)
    {
        var name = Qualified(obj);
        var columns = await ColumnsAsync(connection, obj, ct).ConfigureAwait(false);
        var details = await DescribeAsync(connection, obj, ct).ConfigureAwait(false);
        var sb = new StringBuilder($"CREATE TABLE {name} (\n");
        List<string> lines = [.. columns.Select(c => $"    {Quote(c.Name)} {c.Type}{(c.Default is { } d ? " DEFAULT " + d : "")}{(c.Nullable ? "" : " NOT NULL")}")];
        lines.AddRange(details.Constraints.Select(c => $"    CONSTRAINT {Quote(c.Name)} {c.Definition}"));
        sb.AppendJoin(",\n", lines).Append("\n);\n");
        var constraintNames = details.Constraints.Select(c => c.Name).ToHashSet();
        foreach (var index in details.Indexes.Where(i => !constraintNames.Contains(i.Name))) sb.Append('\n').Append(index.Definition).Append(';');
        if (details.Facts.FirstOrDefault(f => f.Label == "Comment").Value is { } comment)
            sb.Append($"\n\nCOMMENT ON TABLE {name} IS {SqlText.Literal(comment)};");
        foreach (var c in columns.Where(c => c.Comment is not null))
            sb.Append($"\nCOMMENT ON COLUMN {name}.{Quote(c.Name)} IS {SqlText.Literal(c.Comment)};");
        return sb.ToString().TrimEnd();
    }

    async Task<string> TypeDdlAsync(DbConnection connection, DbObject obj, string name, CancellationToken ct)
    {
        switch (obj.Detail)
        {
            case "e":
                var labels = await RowsAsync(connection, "select e.enumlabel from pg_enum e join pg_type t on t.oid = e.enumtypid join pg_namespace n on n.oid = t.typnamespace where n.nspname = @s and t.typname = @n order by e.enumsortorder",
                    ct, ("s", obj.Schema), ("n", obj.Name)).ConfigureAwait(false);
                return $"CREATE TYPE {name} AS ENUM (\n    {string.Join(",\n    ", labels.Select(l => SqlText.Literal(l[0])))}\n);";
            case "c":
                var attrs = await RowsAsync(connection, "select a.attname, format_type(a.atttypid, a.atttypmod) from pg_type t join pg_namespace n on n.oid = t.typnamespace join pg_attribute a on a.attrelid = t.typrelid where n.nspname = @s and t.typname = @n and a.attnum > 0 order by a.attnum",
                    ct, ("s", obj.Schema), ("n", obj.Name)).ConfigureAwait(false);
                return $"CREATE TYPE {name} AS (\n    {string.Join(",\n    ", attrs.Select(a => $"{Quote(S(a[0]))} {S(a[1])}"))}\n);";
            case "d":
                var domain = (await RowsAsync(connection, "select format_type(t.typbasetype, t.typtypmod), t.typnotnull, t.typdefault from pg_type t join pg_namespace n on n.oid = t.typnamespace where n.nspname = @s and t.typname = @n",
                    ct, ("s", obj.Schema), ("n", obj.Name)).ConfigureAwait(false)).First();
                return $"CREATE DOMAIN {name} AS {S(domain[0])}{(domain[2] is string d ? " DEFAULT " + d : "")}{(domain[1] is true ? " NOT NULL" : "")};";
            default:
                return $"-- {name}: a range type (CREATE TYPE … AS RANGE); its definition is not rebuilt here.";
        }
    }

    public string DropSql(DbObject obj) => obj.Kind switch
    {
        DbObjectKind.Function => $"DROP FUNCTION {Qualified(obj)}({obj.Detail});",
        DbObjectKind.Trigger => $"DROP TRIGGER {Quote(obj.Name)} ON {(obj.Schema is { } s ? Quote(s) + "." : "")}{Quote(obj.Table ?? "")};",
        DbObjectKind.MaterializedView => $"DROP MATERIALIZED VIEW {Qualified(obj)};",
        DbObjectKind.Schema => $"DROP SCHEMA {Quote(obj.Name)};",
        DbObjectKind.Database => $"DROP DATABASE {Quote(obj.Name)};",
        _ => $"DROP {obj.Kind.ToString().ToUpperInvariant()} {Qualified(obj)};",
    };

    public async Task<ExplainPlan> ExplainAsync(DbConnection connection, string sql, bool analyze, CancellationToken ct)
    {
        var explain = $"EXPLAIN (FORMAT JSON{(analyze ? ", ANALYZE, BUFFERS" : "")}) {sql}";
        if (!analyze) return ExplainPlan.FromPostgresJson(S(await ScalarAsync(connection, explain, ct).ConfigureAwait(false)));
        // ANALYZE runs the statement: in a transaction rolled back afterwards, so an EXPLAIN ANALYZE of a DELETE deletes nothing.
        // Inside the tab's own transaction (a BEGIN, or auto-commit off) a savepoint is rolled back instead, keeping the rest.
        DbTransaction tx;
        try { tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false); }
        catch (InvalidOperationException)
        {
            await ScalarAsync(connection, "SAVEPOINT postfree_explain", ct).ConfigureAwait(false);
            try { return ExplainPlan.FromPostgresJson(S(await ScalarAsync(connection, explain, ct).ConfigureAwait(false))); }
            finally { await ScalarAsync(connection, "ROLLBACK TO SAVEPOINT postfree_explain; RELEASE SAVEPOINT postfree_explain", CancellationToken.None).ConfigureAwait(false); }
        }
        await using var txScope = tx.ConfigureAwait(false);
        var cmd = Command(connection, explain);
        await using var cmdScope = cmd.ConfigureAwait(false);
        cmd.Transaction = tx;
        var json = S(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
        await tx.RollbackAsync(ct).ConfigureAwait(false);
        return ExplainPlan.FromPostgresJson(json);
    }

    /// <summary>Names the (table oid, column number) pairs of a result's columns, every table in one catalog query.</summary>
    public async Task<IReadOnlyList<SqlColumnSource?>> NameSourcesAsync(DbConnection connection, IReadOnlyList<SqlColumnSource?> sources, CancellationToken ct)
    {
        long[] oids = [.. sources.Where(s => s is { TableOid: > 0, Table: null }).Select(s => (long)s!.TableOid).Distinct()];
        if (oids.Length == 0) return sources;
        var rows = await RowsAsync(connection, """
            select a.attrelid::int8, a.attnum::int4, n.nspname, c.relname, a.attname
            from pg_attribute a join pg_class c on c.oid = a.attrelid join pg_namespace n on n.oid = c.relnamespace
            where a.attrelid = any(@o::oid[]) and a.attnum > 0 and not a.attisdropped
            """, ct, ("o", oids)).ConfigureAwait(false);
        var names = rows.ToDictionary(r => ((uint)(long)r[0]!, (short)(int)r[1]!), r => (Schema: S(r[2]), Table: S(r[3]), Column: S(r[4])));
        return [.. sources.Select(s => s is { TableOid: > 0, Table: null } && names.TryGetValue((s.TableOid, s.Attribute), out var n)
            ? s with { Schema = n.Schema, Table = n.Table, Column = n.Column } : s)];
    }

    // ---- Server dashboard ----

    /// <summary>Sessions of the server (pg_stat_activity), this one excluded.</summary>
    public static async Task<List<object?[]>> SessionsAsync(DbConnection c, CancellationToken ct) => await RowsAsync(c, """
        select pid, usename, datname, application_name, client_addr::text, state, nullif(concat_ws(': ', wait_event_type, wait_event), ''),
               backend_start, xact_start, query_start, query
        from pg_stat_activity where pid <> pg_backend_pid() and backend_type = 'client backend' order by query_start desc nulls last
        """, ct).ConfigureAwait(false);

    public static async Task<List<object?[]>> LocksAsync(DbConnection c, CancellationToken ct) => await RowsAsync(c, """
        select l.pid, l.locktype, l.mode, l.granted, coalesce(cl.relname, l.relation::text, l.transactionid::text, ''), coalesce(a.query, '')
        from pg_locks l left join pg_class cl on cl.oid = l.relation left join pg_stat_activity a on a.pid = l.pid
        where l.pid <> pg_backend_pid() order by l.granted, l.pid
        """, ct).ConfigureAwait(false);

    public static async Task<List<object?[]>> DatabaseSizesAsync(DbConnection c, CancellationToken ct) =>
        await RowsAsync(c, "select datname, pg_database_size(datname) from pg_database where datallowconn order by 2 desc", ct).ConfigureAwait(false);

    /// <summary>Transactions committed and rolled back since the server started (all databases), and open connections: sampled for the sparkline.</summary>
    public static async Task<(long Transactions, long Connections)> CountersAsync(DbConnection c, CancellationToken ct)
    {
        var r = (await RowsAsync(c, "select coalesce(sum(xact_commit + xact_rollback), 0)::bigint, (select count(*) from pg_stat_activity)::bigint from pg_stat_database", ct).ConfigureAwait(false))[0];
        return ((long)r[0]!, (long)r[1]!);
    }

    /// <summary>pg_cancel_backend (stop its query) or pg_terminate_backend (close its connection). False when it was already gone.</summary>
    public static async Task<bool> SignalBackendAsync(DbConnection c, int pid, bool terminate, CancellationToken ct) =>
        await ScalarAsync(c, terminate ? "select pg_terminate_backend(@p)" : "select pg_cancel_backend(@p)", ct, ("p", pid)).ConfigureAwait(false) is true;
}
