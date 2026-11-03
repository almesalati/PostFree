using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

public sealed class SqlTransactionsTests
{
    [Theory]
    [InlineData(false, new[] { "BEGIN" }, true)]
    [InlineData(false, new[] { "  -- open\n/* explicit */ start transaction isolation level serializable" }, true)]
    [InlineData(false, new[] { "BEGIN IMMEDIATE TRANSACTION" }, true)]        // SQLite
    [InlineData(true, new[] { "update t set a = 1", "COMMIT" }, false)]
    [InlineData(true, new[] { "end" }, false)]
    [InlineData(true, new[] { "ROLLBACK" }, false)]
    [InlineData(true, new[] { "rollback to savepoint s1" }, true)]
    [InlineData(true, new[] { "ROLLBACK TRANSACTION TO s1" }, true)]           // SQLite
    [InlineData(true, new[] { "PREPARE TRANSACTION 'x'" }, false)]
    [InlineData(false, new[] { "select 1", "DO $$ BEGIN PERFORM 1; END $$" }, false)]
    [InlineData(false, new[] { "begin", "insert into t values (1)", "commit", "begin" }, true)]
    [InlineData(true, new[] { "select 'commit'" }, true)]
    public void State_after_a_run_follows_the_leading_keywords(bool before, string[] statements, bool after) =>
        Assert.Equal(after, SqlTransactions.After(before, statements));
}
