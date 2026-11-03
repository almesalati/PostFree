using System.Data.Common;
using PostFree.Core.Sql;
using static PostFree.Core.Sql.SqlEngines;

namespace PostFree.Core.Erd;

/// <summary>A migration step failed: the transaction was rolled back and nothing changed.</summary>
public sealed class ErdMigrationException(string message, ErdStep? step, Exception? inner) : Exception(message, inner)
{
    public ErdStep? Step { get; } = step;
}

/// <summary>Runs a migration in one transaction: all of it or, on the first error, none of it.</summary>
public static class ErdMigrator
{
    /// <summary>
    /// Applies <paramref name="script"/> on <paramref name="c"/>. SQLite scripts that rebuild tables run with foreign keys off
    /// (restored afterwards) and check every foreign key before committing; a violation rolls back.
    /// </summary>
    public static async Task ApplyAsync(DbConnection c, ErdScript script, CancellationToken ct)
    {
        if (script.Errors.Count > 0) throw new ErdMigrationException(string.Join("\n", script.Errors), null, null);
        if (script.IsEmpty) return;
        var sqlite = script.Engine == DbEngine.Sqlite;
        var restoreForeignKeys = false;
        if (sqlite && script.ForeignKeysOff)
        {
            restoreForeignKeys = await ScalarAsync(c, "PRAGMA foreign_keys", ct).ConfigureAwait(false) is 1L;
            await ExecAsync(c, null, "PRAGMA foreign_keys = OFF", ct).ConfigureAwait(false);
        }
        try
        {
            var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var txScope = tx.ConfigureAwait(false);
            ErdStep? current = null;
            try
            {
                foreach (var step in script.Steps)
                {
                    current = step;
                    await ExecAsync(c, tx, step.Sql, ct).ConfigureAwait(false);
                }
                current = null;
                if (sqlite && script.ForeignKeysOff)
                {
                    var cmd = Command(c, "PRAGMA foreign_key_check");
                    await using var cmdScope = cmd.ConfigureAwait(false);
                    cmd.Transaction = tx;
                    var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    await using var readerScope = reader.ConfigureAwait(false);
                    if (await reader.ReadAsync(ct).ConfigureAwait(false))
                        throw new ErdMigrationException($"Rows of {reader.GetValue(0)} reference a missing row of {reader.GetValue(2)}: the foreign key check failed.", null, null);
                }
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException or ErdMigrationException or OperationCanceledException)
            {
                try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception rollback) when (rollback is DbException or InvalidOperationException) { /* the connection already ended it */ }
                if (ex is ErdMigrationException or OperationCanceledException) throw;
                throw new ErdMigrationException(current is null ? ex.Message : $"{current.Comment}: {ex.Message}\n\n{current.Sql}", current, ex);
            }
        }
        finally
        {
            if (sqlite && script.ForeignKeysOff)
            {
                try
                {
                    await ExecAsync(c, null, "PRAGMA legacy_alter_table = OFF", CancellationToken.None).ConfigureAwait(false);
                    if (restoreForeignKeys) await ExecAsync(c, null, "PRAGMA foreign_keys = ON", CancellationToken.None).ConfigureAwait(false);
                }
                catch (DbException) { /* a broken connection is reopened by its owner */ }
            }
        }
    }

    static async Task ExecAsync(DbConnection c, DbTransaction? tx, string sql, CancellationToken ct)
    {
        var cmd = Command(c, sql);
        await using var cmdScope = cmd.ConfigureAwait(false);
        cmd.Transaction = tx;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
