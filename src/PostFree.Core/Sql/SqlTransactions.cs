namespace PostFree.Core.Sql;

/// <summary>Whether a session is inside a transaction after a run, from the statements' leading keywords (PostgreSQL and SQLite).</summary>
// NOTE: reads statement text, not the server's state: a COMMIT inside a procedure, or a transaction a function opens, isn't seen.
// Npgsql's connector state (or SQLite's sqlite3_get_autocommit) after each run is the upgrade.
public static class SqlTransactions
{
    /// <summary>Starting from <paramref name="inTransaction"/>, the state after <paramref name="statements"/> ran in order.</summary>
    public static bool After(bool inTransaction, IEnumerable<string> statements)
    {
        foreach (var statement in statements)
            inTransaction = Keywords(statement) switch
            {
                ["begin", ..] or ["start", "transaction", ..] => true,
                ["rollback", "to", ..] or ["rollback", "transaction" or "work", "to", ..] => inTransaction, // to a savepoint: still open
                ["commit" or "end" or "abort" or "rollback", ..] => false,
                ["prepare", "transaction", ..] => false, // PostgreSQL: the prepared transaction leaves the session
                _ => inTransaction,
            };
        return inTransaction;
    }

    /// <summary>The first three words, lower case, after whitespace and comments.</summary>
    static List<string> Keywords(string sql)
    {
        List<string> words = [];
        var i = 0;
        while (i < sql.Length && words.Count < 3)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c)) i++;
            else if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') i = sql.IndexOf('\n', i) is var nl and >= 0 ? nl + 1 : sql.Length;
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*') i = sql.IndexOf("*/", i + 2, StringComparison.Ordinal) is var end and >= 0 ? end + 2 : sql.Length;
            else if (char.IsLetter(c))
            {
                var start = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                words.Add(sql[start..i].ToLowerInvariant());
            }
            else break; // anything else ends the leading keywords
        }
        return words;
    }
}
