using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using PostFree.Core.Mcp;
using PostFree.Core.Sql;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

/// <summary>The SQL client: what is in a database, read-only queries and their plans, changes the user allows one by one, saved queries and the history.</summary>
static partial class Mcp
{
    /// <summary>Longer SQL isn't read before it is allowed.</summary>
    const int MaxShownSql = 8000;
    const int MaxHistory = 200;

    static readonly (string, string, string, bool) Connection = ("connection", "string", "Connection name from get_workspace; can be left out with queryId", false);
    static readonly (string, string, string, bool) Database = ("database", "string", "PostgreSQL: another database on that server; default the connection's own", false);
    static readonly (string, string, string, bool) QueryId = ("queryId", "string", "Instead of sql: a saved query's id from list_queries", false);

    static McpTool[] SqlTools(MainViewModel main) =>
    [
        new("describe_database",
            "What is in a database: its schemas, tables and views with their columns and types, and functions. With table, one table or view in full: also keys, defaults, constraints, indexes, size and, for a view or with ddl, its SQL. Use it before you write a query.",
            Schema(("connection", "string", "Connection name from get_workspace", true), Database, ("table", "string", "One table or view, as name or schema.name", false),
                ("query", "string", "Only tables, views and functions whose name contains this", false), ("ddl", "boolean", "With table: also its CREATE statement", false)),
            (a, c) => DescribeDatabaseAsync(main, a, c.Token)) { ReadOnly = true },
        new("query_database",
            $"Runs one read-only SQL statement on a database connection of the workspace and returns the rows, at most {SqlScript.MaxRows}. It says when there are more. Use describe_database for the tables and columns.",
            Schema(Connection, Database, ("sql", "string", "One statement; $1, $2… for parameters", false), QueryId, ("parameters", "array", "Parameter values in order", false),
                ("limit", "integer", $"Most rows to return, 1 to {SqlScript.MaxRows} (default)", false), ("format", "string", "json (default): row objects; csv: shorter for many rows", false)),
            (a, c) => QueryAsync(main, a, c.Token)) { ReadOnly = true },
        new("explain_query",
            "Shows how the database would run a statement: its plan with costs, and on PostgreSQL with analyze the measured times, the slowest steps and wrong row estimates.",
            Schema(Connection, Database, ("sql", "string", "One statement, with values instead of parameters", false), QueryId,
                ("analyze", "boolean", "PostgreSQL: run it, read-only, to measure it", false)),
            (a, c) => ExplainAsync(main, a, c.Token)) { ReadOnly = true },
        new("execute_sql",
            "Changes a database: INSERT, UPDATE, DELETE, CREATE and so on, one or more statements in one transaction, so all of them apply or none. The user always sees the SQL and has to allow it. " +
            "Say first what it changes. Leave out BEGIN and COMMIT. Not for statements that can't run in a transaction, such as VACUUM or CREATE DATABASE.",
            Schema(Connection, Database, ("sql", "string", "The statements, with values instead of parameters", false), QueryId),
            (a, c) => ExecuteSqlAsync(main, a, c)) { Destructive = true },
        new("list_queries", "Lists the workspace's saved SQL queries: id, name, connection.", Schema(("query", "string", "Only lines containing this text", false)),
            (a, _) => OnUi(() => ListQueries(Workspace(main), Str(a, "query")))) { ReadOnly = true },
        new("get_query", "Returns a saved query's SQL.", Schema(("id", "string", "Id from list_queries", true)),
            (a, _) => OnUi(() => FindQuery(Workspace(main), Required(a, "id")) is var q ? $"{QueryLine(Workspace(main), q)}\n\n{q.Sql}" : "")) { ReadOnly = true },
        new("save_query",
            "Saves a SQL query in the workspace, or changes a saved one; what you leave out stays. It is shared through git. Refused while the user has unsaved edits in it.",
            Schema(("id", "string", "The query to change; leave out to save a new one", false), ("name", "string", "Its name", false), ("sql", "string", "The SQL", false), Connection, Database),
            (a, _) => SaveQueryAsync(main, a)) { Destructive = true },
        new("sql_history", "The SQL run lately in PostFree on this computer, newest first, with its time, rows and error.",
            Schema(("connection", "string", "Only this connection", false), ("failed", "boolean", "Only what failed", false), ("limit", "integer", $"Default 20, at most {MaxHistory}", false)),
            (a, _) => SqlHistoryAsync(main, a)) { ReadOnly = true },
    ];

    // ---- What a call names ----

    static DbConnectionModel FindConnection(WorkspaceViewModel ws, string name) =>
        ws.Databases.Tree.FindConnection(name) ?? (Guid.TryParse(name, out var id) ? ws.Databases.Tree.FindConnection(id) : null)
            ?? throw new McpToolException($"No database connection \"{name}\". Use get_workspace.");

    static SavedQuery FindQuery(WorkspaceViewModel ws, string id) =>
        Guid.TryParse(id, out var guid) && ws.Databases.Tree.AllQueries().FirstOrDefault(q => q.Id == guid) is { } query ? query : throw new McpToolException("No saved query with that id. Use list_queries.");

    static string? DatabaseOf(DbConnectionModel connection, string? database) => database is not { Length: > 0 } ? null
        : connection.Engine == DbEngine.Postgres ? database : throw new McpToolException("A SQLite connection has one database; leave out database.");

    /// <summary>The SQL of a call, or of the saved query it names, and where it runs. The target is resolved here once: what the user is shown is what is opened.</summary>
    static (DbConnectionModel Connection, SqlTarget Target, string? Database, string Sql) SqlCall(WorkspaceViewModel ws, JsonElement a)
    {
        var saved = Str(a, "queryId") is { Length: > 0 } id ? FindQuery(ws, id) : null;
        if (saved is not null && Str(a, "sql") is { Length: > 0 }) throw new McpToolException("Give sql or queryId, not both.");
        var connection = Str(a, "connection") is { Length: > 0 } name ? FindConnection(ws, name)
            : saved?.ConnectionId is { } own ? ws.Databases.Tree.FindConnection(own) ?? throw new McpToolException("The query's connection isn't in the workspace; name another one.")
            : throw new McpToolException("connection is required.");
        var database = DatabaseOf(connection, Str(a, "database")) ?? (saved?.ConnectionId == connection.Id && connection.Engine == DbEngine.Postgres ? saved.Database : null);
        var sql = saved?.Sql ?? Required(a, "sql");
        if (SqlPrompts.Find(sql).Count > 0) throw new McpToolException("This SQL asks for {{$prompt}} values. Pass it as sql with the values filled in, or have the user run it.");
        return (connection, ws.Databases.Target(connection), string.IsNullOrEmpty(database) ? null : database, sql);
    }

    /// <summary>Runs database work on the pool, for at most <see cref="QueryTimeout"/>.</summary>
    static async Task<T> LimitedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(QueryTimeout);
        try { return await Task.Run(() => work(limit.Token), limit.Token).ConfigureAwait(false); }
        catch (Exception ex) when ((ex is OperationCanceledException or DbException) && limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new McpToolException($"It took longer than {QueryTimeout.TotalSeconds} s and was cancelled.");
        }
    }

    // ---- Reading ----

    static async Task<string> DescribeDatabaseAsync(MainViewModel main, JsonElement a, CancellationToken ct)
    {
        var (table, query, ddl) = (Str(a, "table"), Str(a, "query"), Prop(a, "ddl", JsonValueKind.True) is not null);
        return await LimitedAsync(limit => Start(() =>
        {
            var databases = Workspace(main).Databases;
            var connection = FindConnection(Workspace(main), Required(a, "connection"));
            var database = DatabaseOf(connection, Str(a, "database"));
            return databases.MetadataAsync(connection, database, async (engine, open, token) =>
            {
                var schema = await engine.SchemaAsync(open, token).ConfigureAwait(false);
                return string.IsNullOrEmpty(table)
                    ? ShowSchema(connection, schema, connection.Engine == DbEngine.Postgres ? await engine.DatabasesAsync(open, token).ConfigureAwait(false) : [], query)
                    : await ShowTableAsync(engine, open, schema, table, ddl, token).ConfigureAwait(false);
            }, limit);
        }), ct).ConfigureAwait(false);
    }

    static string ShowSchema(DbConnectionModel connection, SqlSchema schema, IReadOnlyList<string> databases, string? query)
    {
        bool Shown(string name) => string.IsNullOrEmpty(query) || name.Contains(query, StringComparison.OrdinalIgnoreCase);
        var tables = schema.Tables.Where(t => Shown($"{t.Schema}.{t.Name}")).ToList();
        var functions = schema.Functions.Where(f => Shown($"{f.Schema}.{f.Name}")).ToList();
        var full = Write(columns: true);
        // Cut in the middle, a list would look complete.
        return full.Length <= MaxBodyChars ? full : Cut("There is too much to show the columns. Narrow it with query, or name a table.\n" + Write(columns: false));

        string Write(bool columns)
        {
            var sb = new StringBuilder();
            sb.Append(connection.Name).Append(" (").Append(SqlEngines.Name(connection.Engine)).AppendLine(")");
            if (databases.Count > 0) sb.Append("Databases on the server: ").AppendJoin(", ", databases).AppendLine();
            sb.Append("Schemas: ").AppendJoin(", ", schema.Schemas).AppendLine();
            foreach (var t in tables)
            {
                sb.Append(t.IsView ? "view   " : "table  ").Append(t.Schema).Append('.').Append(t.Name);
                if (columns) sb.Append(" (").AppendJoin(", ", t.Columns.Select(c => $"{c.Name} {c.Type}")).Append(')');
                sb.AppendLine();
            }
            foreach (var f in functions) sb.Append("function  ").Append(f.Schema).Append('.').Append(f.Name).Append('(').Append(f.Arguments).AppendLine(")");
            if (tables.Count + functions.Count == 0) sb.AppendLine(string.IsNullOrEmpty(query) ? "It has no tables." : "Nothing matches.");
            return sb.ToString();
        }
    }

    static async Task<string> ShowTableAsync(ISqlEngine engine, DbConnection open, SqlSchema schema, string name, bool ddl, CancellationToken ct)
    {
        List<SqlTable> Named(StringComparison how) => [.. schema.Tables.Where(t => string.Equals(t.Name, name, how) || string.Equals($"{t.Schema}.{t.Name}", name, how))];
        var found = Named(StringComparison.Ordinal) is { Count: > 0 } exact ? exact : Named(StringComparison.OrdinalIgnoreCase);
        if (found is not [var table])
            throw new McpToolException(found.Count == 0 ? $"No table or view \"{name}\". Leave out table to list them." : $"Several have that name: {string.Join(", ", found.Select(t => $"{t.Schema}.{t.Name}"))}.");
        var kind = table.IsView ? DbObjectKind.View : DbObjectKind.Table;
        if (table.IsView && engine.SchemaFolders.Contains(DbObjectKind.MaterializedView)
            && (await engine.ObjectsAsync(open, table.Schema, DbObjectKind.MaterializedView, ct).ConfigureAwait(false)).Any(o => o.Name == table.Name)) kind = DbObjectKind.MaterializedView;
        var item = new DbObject(kind, table.Name, table.Schema);
        var details = await engine.DescribeAsync(open, item, ct).ConfigureAwait(false);
        var sb = new StringBuilder();
        sb.Append(table.Schema).Append('.').AppendLine(table.Name);
        foreach (var (label, value) in details.Facts.Where(f => f.Value.Length > 0)) sb.Append("  ").Append(label).Append(": ").AppendLine(value);
        sb.AppendLine("Columns:");
        foreach (var c in details.Columns)
            sb.Append("  ").Append(c.Name).Append("  ").Append(c.Type).Append(c.PrimaryKey ? "  primary key" : "").Append(c.Nullable ? "" : "  not null")
                .Append(c.Default is { Length: > 0 } value ? $"  default {value}" : "").AppendLine(c.Comment is { Length: > 0 } comment ? $"  -- {comment}" : "");
        if (details.Constraints.Count > 0) sb.AppendLine("Constraints:");
        foreach (var c in details.Constraints) sb.Append("  ").Append(c.Name).Append("  ").Append(c.Kind).Append("  ").AppendLine(c.Definition);
        if (details.Indexes.Count > 0) sb.AppendLine("Indexes:");
        foreach (var i in details.Indexes) sb.Append("  ").Append(i.Name).Append("  ").AppendLine(i.Definition);
        if (ddl || table.IsView) sb.AppendLine().AppendLine(await engine.DdlAsync(open, item, ct).ConfigureAwait(false));
        return Cut(sb.ToString());
    }

    static async Task<string> QueryAsync(MainViewModel main, JsonElement a, CancellationToken ct)
    {
        var limit = Int(a, "limit") ?? SqlScript.MaxRows;
        if (limit is < 1 or > SqlScript.MaxRows) throw new McpToolException($"limit must be from 1 to {SqlScript.MaxRows}.");
        var csv = (Str(a, "format") ?? "json").ToLowerInvariant() switch { "json" => false, "csv" => true, _ => throw new McpToolException("format must be json or csv.") };
        var parameters = SqlScript.Args(Prop(a, "parameters", JsonValueKind.Array)?.GetRawText());
        var (_, target, database, sql) = await OnUi(() => SqlCall(Workspace(main), a)).ConfigureAwait(false);
        var result = await LimitedAsync(token => SqlScript.ReadAsync(target, database, sql, parameters, limit, csv, token), ct).ConfigureAwait(false);
        return Cut(result.Text) + (result.HasMore ? $"\n(The first {limit} rows: there are more. Narrow it, aggregate, or page with LIMIT and OFFSET.)" : "");
    }

    static async Task<string> ExplainAsync(MainViewModel main, JsonElement a, CancellationToken ct)
    {
        var analyze = Prop(a, "analyze", JsonValueKind.True) is not null;
        var (_, target, database, sql) = await OnUi(() => SqlCall(Workspace(main), a)).ConfigureAwait(false);
        // EXPLAIN goes in front of the text, so a second statement would simply run.
        if (SqlText.Split(sql) is not [var (start, length)]) throw new McpToolException("Give one statement.");
        var plan = await LimitedAsync(async token =>
        {
            var engine = SqlEngines.For(target.Engine);
            var open = await engine.OpenAsync(target with { ReadOnly = true }, database, token).ConfigureAwait(false); // analyze runs the statement
            await using var scope = open.ConfigureAwait(false);
            return await engine.ExplainAsync(open, sql.Substring(start, length), analyze, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return Cut(ShowPlan(plan) + (analyze && !plan.Analyzed ? "\n(SQLite can't measure a plan.)" : ""));
    }

    internal static string ShowPlan(ExplainPlan plan)
    {
        var sb = new StringBuilder();
        static string N(double? n) => n?.ToString("0.##", CultureInfo.InvariantCulture) ?? "?";
        void Walk(PlanNode node, int depth)
        {
            sb.Append(' ', depth * 2).Append(node.Title);
            if (node.TotalCost is not null) sb.Append("  cost ").Append(N(node.TotalCost)).Append(", rows ").Append(N(node.PlanRows));
            if (node.ActualRows is not null) sb.Append(" (actual ").Append(N(node.ActualRows)).Append(node.Loops > 1 ? $" × {N(node.Loops)} loops" : "").Append("), own time ").Append(N(node.ExclusiveMs)).Append(" ms");
            sb.AppendLine();
            foreach (var detail in node.Details) sb.Append(' ', depth * 2 + 4).AppendLine(detail);
            foreach (var child in node.Children) Walk(child, depth + 1);
        }
        Walk(plan.Root, 0);
        if (!plan.Analyzed) return sb.ToString();
        sb.AppendLine().Append("Planning ").Append(N(plan.PlanningMs)).Append(" ms, execution ").Append(N(plan.ExecutionMs)).AppendLine(" ms");
        sb.Append("Slowest: ").AppendJoin("; ", plan.Root.DepthFirst().OrderByDescending(n => n.ExclusiveMs).Take(3).Select(n => $"{n.Title} {N(n.ExclusiveMs)} ms")).AppendLine();
        foreach (var n in plan.Root.DepthFirst().Where(n => n.Misestimate is > 10 or < 0.1))
            sb.Append("Wrong estimate: ").Append(n.Title).Append(", ").Append(N(n.PlanRows)).Append(" rows expected, ").Append(N(n.ActualRows)).AppendLine(" came. Statistics may be old (ANALYZE), or the condition is hard to estimate.");
        return sb.ToString();
    }

    // ---- Changing ----

    static async Task<string> ExecuteSqlAsync(MainViewModel main, JsonElement a, McpCall call)
    {
        var (root, (connection, target, database, sql)) = await OnUi(() => (Workspace(main).Workspace.Root, SqlCall(Workspace(main), a))).ConfigureAwait(false);
        if (target.ReadOnly) throw new McpToolException($"The connection {connection.Name} is read-only. Only the user can change that, in its settings.");
        var statements = SqlBatch.Statements(sql);
        // Asked whatever the settings are: no git history brings a database back.
        await AskAsync(call, "Change this database?", ShownSql(connection, target, database, sql, statements), "Run").ConfigureAwait(false);

        var started = DateTimeOffset.Now;
        SqlBatchResult result;
        try { result = await LimitedAsync(token => SqlBatch.ExecuteAsync(target, database, statements, SqlScript.MaxRows, token), call.Token).ConfigureAwait(false); }
        catch (Exception ex)
        {
            await RecordAsync(0, ex is OperationCanceledException ? "Cancelled." : ex.Message).ConfigureAwait(false);
            if (ex is OperationCanceledException) throw;
            throw;
        }
        await RecordAsync(result.Results.Sum(r => (long)r.Rows.Count), null).ConfigureAwait(false);
        var sb = new StringBuilder("Committed.\n").AppendJoin('\n', result.Messages).AppendLine();
        foreach (var set in result.Results)
        {
            sb.AppendLine(SqlValues.ToJson([.. set.Columns.Select(c => c.Name)], [.. set.Columns.Select(c => SqlTypes.KindOf(c.Type, c.Name))], set.Rows, indented: false));
            if (set.HasMore) sb.Append("(The first ").Append(set.Rows.Count).AppendLine(" rows: there are more.)");
        }
        return Cut(sb.ToString());

        // In the user's own history, so they can see later what a client ran.
        Task RecordAsync(long rows, string? error) => Task.Run(() =>
        {
            try { new SqlHistory(root).Append(new(started, connection.Id, database, sql.Trim(), (DateTimeOffset.Now - started).TotalMilliseconds, rows, error)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // what happened in the database is what the client must hear
        });
    }

    /// <summary>The question about <paramref name="sql"/>: all of it, as the database reads it. SQL that can't be shown so is refused.</summary>
    internal static string ShownSql(DbConnectionModel connection, SqlTarget target, string? database, string sql, IReadOnlyList<string> statements)
    {
        if (sql.Length > MaxShownSql) throw new McpToolException($"That is over {MaxShownSql} characters, too long for the user to check. Split it, or save it with save_query for the user to run.");
        var text = sql.ReplaceLineEndings("\n").Replace('\t', ' '); // a lone \r ends a -- comment too
        // The rest of the control characters aren't drawn, and these turn the text around: the user would allow something else than they read.
        if (text.Any(c => c != '\n' && char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069')) throw new McpToolException("The SQL has control or text direction characters that can't be shown. Remove them.");
        var where = target.Engine == DbEngine.Sqlite ? target.File : $"{target.Host}{(target.Port is { } port ? $":{port}" : "")}/{database ?? target.Database}";
        var sb = new StringBuilder();
        sb.Append(OneLine(connection.Name)).Append("  (").Append(OneLine(where ?? "")).Append(")\n");
        if (statements.Count > 1) sb.Append(statements.Count).Append(" statements, in one transaction\n");
        if (statements.Any(SqlText.IsDestructive)) sb.Append("Careful: this drops something, or changes or deletes every row of a table.\n");
        return sb.Append('\n').Append(text.Trim()).ToString();
    }

    // ---- Saved queries and history ----

    static string QueryLine(WorkspaceViewModel ws, SavedQuery q)
    {
        var folder = "";
        for (var g = q.Group; g is { Parent: not null }; g = g.Parent) folder = $"{g.Name}/{folder}";
        var connection = q.ConnectionId is { } id ? ws.Databases.Tree.FindConnection(id)?.Name ?? "(missing connection)" : "(no connection)";
        return $"{q.Id}  {folder}{q.Name}  {connection}{(q.Database is { Length: > 0 } database ? "/" + database : "")}";
    }

    static string ListQueries(WorkspaceViewModel ws, string? query)
    {
        var lines = ws.Databases.Tree.AllQueries().Select(q => QueryLine(ws, q)).Where(l => string.IsNullOrEmpty(query) || l.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        return lines.Count > 0 ? Cut(string.Join('\n', lines)) : string.IsNullOrEmpty(query) ? "No saved queries." : "Nothing matches.";
    }

    static Task<string> SaveQueryAsync(MainViewModel main, JsonElement a) => StartQuietly(async () =>
    {
        var ws = Workspace(main);
        var old = Str(a, "id") is { Length: > 0 } id ? FindQuery(ws, id) : null;
        if (old is not null && ws.Tabs.OfType<SqlQueryTabViewModel>().Any(t => t.IsDirty && t.Saved?.Id == old.Id)) throw new McpToolException("The query has unsaved edits in PostFree. Ask the user to save or discard them.");
        var connection = Str(a, "connection") is { Length: > 0 } name ? FindConnection(ws, name) : old?.ConnectionId is { } saved ? ws.Databases.Tree.FindConnection(saved) : null;
        if (connection is null && Str(a, "database") is { Length: > 0 }) throw new McpToolException("database needs a connection.");
        var moved = connection is not null && connection.Id != old?.ConnectionId;
        var query = new SavedQuery
        {
            Id = old?.Id ?? Guid.NewGuid(),
            Name = Str(a, "name")?.Trim() is { Length: > 0 } given ? given : old?.Name ?? throw new McpToolException("name is required."),
            Sql = Str(a, "sql") ?? old?.Sql ?? throw new McpToolException("sql is required."),
            ConnectionId = connection?.Id ?? old?.ConnectionId,
            Database = connection is not null && DatabaseOf(connection, Str(a, "database")) is { } database ? database : moved ? null : old?.Database,
            Path = old?.Path ?? "",
            Group = old?.Group,
        };
        if (Hide(ws, query.Sql, SecretValues(ws)) != query.Sql) throw new McpToolException("The SQL has a secret's value in it, and saved queries are shared through git.");
        return await ws.Databases.SaveQueryAsync(query) is { } done ? $"Saved {QueryLine(ws, done)}" : throw new McpToolException("The query could not be written (see PostFree).");
    });

    static async Task<string> SqlHistoryAsync(MainViewModel main, JsonElement a)
    {
        var limit = Math.Clamp(Int(a, "limit") ?? 20, 1, MaxHistory);
        var failed = Prop(a, "failed", JsonValueKind.True) is not null;
        var (root, only, names) = await OnUi(() =>
        {
            var ws = Workspace(main);
            return (ws.Workspace.Root, Str(a, "connection") is { Length: > 0 } name ? FindConnection(ws, name).Id : (Guid?)null, ws.Databases.Connections.ToDictionary(c => c.Id, c => c.Name));
        }).ConfigureAwait(false);
        var entries = await Task.Run(() => new SqlHistory(root).Load()).ConfigureAwait(false);
        var sb = new StringBuilder();
        foreach (var e in entries.Where(e => (only is null || e.ConnectionId == only) && (!failed || e.Error is not null)).Take(limit))
        {
            sb.Append(CultureInfo.InvariantCulture, $"{e.At:u}  {(e.ConnectionId is { } id ? names.GetValueOrDefault(id) : null) ?? "(no connection)"}{(e.Database is { Length: > 0 } d ? "/" + d : "")}  {e.Ms:0} ms  {e.Rows} rows").AppendLine();
            sb.Append("  ").AppendLine(e.Sql.ReplaceLineEndings("\n  "));
            if (e.Error is { } error) sb.Append("  Error: ").AppendLine(error.ReplaceLineEndings("\n  "));
        }
        return sb.Length > 0 ? Cut(sb.ToString()) : "Nothing matches.";
    }
}
