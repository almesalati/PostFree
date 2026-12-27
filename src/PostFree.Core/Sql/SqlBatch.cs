using System.Data.Common;

namespace PostFree.Core.Sql;

/// <param name="Messages">What each statement did ("INSERT: 1 row affected in 2 ms") and the server's notices.</param>
/// <param name="Results">Rows the statements returned; <see cref="SqlResultSet.HasMore"/>: rows past the limit were dropped.</param>
public sealed record SqlBatchResult(IReadOnlyList<string> Messages, IReadOnlyList<SqlResultSet> Results);

/// <summary>Statements that change a database, in one transaction: all of them, or on the first error none.</summary>
public static class SqlBatch
{
    /// <summary>The statements of <paramref name="sql"/>. One that ends or nests the transaction is refused: it would keep half of a failed batch.</summary>
    public static IReadOnlyList<string> Statements(string sql)
    {
        List<string> statements = [.. SqlText.Split(sql).Select(s => sql.Substring(s.Start, s.Length))];
        if (statements.Count == 0) throw new InvalidOperationException("No SQL given.");
        foreach (var statement in statements)
        {
            var words = SqlText.Tokens(statement).Where(t => t.Kind != SqlTokenKind.Comment).Take(2).Select(t => t.Text(statement).ToUpperInvariant()).ToList();
            if (words is ["BEGIN" or "START" or "COMMIT" or "END" or "ROLLBACK" or "ABORT" or "SAVEPOINT" or "RELEASE", ..] or ["PREPARE", "TRANSACTION"])
                throw new InvalidOperationException($"Leave out {words[0]}: the statements already run in one transaction.");
        }
        return statements;
    }

    /// <summary>Runs <paramref name="statements"/> and commits. An error or a cancellation rolls back and throws.</summary>
    public static async Task<SqlBatchResult> ExecuteAsync(SqlTarget target, string? database, IReadOnlyList<string> statements, int maxRows, CancellationToken ct)
    {
        var engine = SqlEngines.For(target.Engine);
        var connection = await engine.OpenAsync(target, database, ct).ConfigureAwait(false);
        await using var connectionScope = connection.ConfigureAwait(false);
        List<string> messages = [];
        List<SqlResultSet> results = [];
        HashSet<SqlResultSet> dropped = [];
        SqlMessage? error = null;
        await ExecAsync(connection, "BEGIN", ct).ConfigureAwait(false);
        try
        {
            var run = new SqlRun(connection, engine, statements);
            await using (run.ConfigureAwait(false))
                // To the end: leaving rows unread would cancel the statement, and the transaction with it.
                do await run.ContinueAsync(maxRows, Report, ct).ConfigureAwait(false);
                while (!run.IsDone);
            ct.ThrowIfCancellationRequested();
            if (error is not null)
                throw new InvalidOperationException((statements.Count > 1 && error.Statement is { } at ? $"Statement {at + 1}: {error.Text}" : error.Text) + "\nNothing was changed: the transaction was rolled back.");
            try { await ExecAsync(connection, "COMMIT", CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
            {
                // The server may have committed before the connection went.
                throw new InvalidOperationException(connection.State == System.Data.ConnectionState.Open ? $"{ex.Message}\nNothing was changed: the commit failed."
                    : $"{ex.Message}\nThe connection was lost during the commit. Check in the database whether the changes are there.", ex);
            }
        }
        catch
        {
            try { await ExecAsync(connection, "ROLLBACK", CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException) { } // the connection is gone, and its transaction with it
            throw;
        }
        return new(messages, results);

        void Report(SqlRunEvent e)
        {
            switch (e)
            {
                case SqlResultStarted started: results.Add(started.Result); break;
                case SqlRowsRead read:
                    var room = Math.Max(0, maxRows - read.Result.Rows.Count);
                    read.Result.Rows.AddRange(read.Rows.Take(room));
                    if (read.Rows.Count > room) dropped.Add(read.Result);
                    read.Result.HasMore |= dropped.Contains(read.Result);
                    break;
                case SqlMessage { Kind: SqlMessageKind.Error } failed: error ??= failed; break;
                case SqlMessage message: messages.Add(message.Text); break;
            }
        }
    }

    static async Task ExecAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using var commandScope = command.ConfigureAwait(false);
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
