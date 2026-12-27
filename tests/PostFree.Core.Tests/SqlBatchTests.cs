using Microsoft.Data.Sqlite;
using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>Changes in one transaction (all or nothing), and what a read-only query says about rows it left out. PostgreSQL's are in PostgresEngineTests.</summary>
public sealed class SqlBatchTests : IDisposable
{
    readonly string _file = Path.Combine(Path.GetTempPath(), "pf-batch-" + Guid.NewGuid().ToString("N") + ".db");
    readonly SqlTarget _target;
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    public SqlBatchTests()
    {
        SqliteEngine.CreateFile(_file);
        _target = new(DbEngine.Sqlite, null, null, null, null, null, null, _file, null, false);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    Task<SqlBatchResult> Run(string sql, int rows = 100) => SqlBatch.ExecuteAsync(_target, null, SqlBatch.Statements(sql), rows, Ct);
    async Task<string> Read(string sql) => (await SqlScript.ReadAsync(_target, null, sql, [], 100, csv: true, Ct)).Text;

    [Fact]
    public async Task All_statements_apply_or_none()
    {
        var made = await Run("create table t (a integer primary key, b text); insert into t values (1, 'x;y'), (2, null)");
        Assert.Contains(made.Messages, m => m.StartsWith("INSERT: 2 rows affected", StringComparison.Ordinal));

        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("delete from t; create table u (a); insert into t values (1, 'a'), (1, 'b')"));
        Assert.StartsWith("Statement 3:", failed.Message);
        Assert.Contains("rolled back", failed.Message);
        Assert.Equal("a,b\r\n1,x;y\r\n2,\r\n", await Read("select * from t"));
        Assert.Equal("n\r\n0\r\n", await Read("select count(*) as n from sqlite_schema where name = 'u'"));
    }

    [Fact]
    public async Task Rows_past_the_limit_are_dropped_but_the_change_is_whole()
    {
        await Run("create table t (a integer)");
        var result = await Run("with recursive n(i) as (select 1 union all select i + 1 from n where i < 50) insert into t select i from n returning a", rows: 7);
        var set = Assert.Single(result.Results);
        Assert.Equal((7, true), (set.Rows.Count, set.HasMore));
        Assert.Equal("n\r\n50\r\n", await Read("select count(*) as n from t"));

        Assert.True((await SqlScript.ReadAsync(_target, null, "select a from t", [], 49, csv: false, Ct)).HasMore);
        Assert.False((await SqlScript.ReadAsync(_target, null, "select a from t", [], 50, csv: false, Ct)).HasMore);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("delete from t; /* x */ COMMIT; delete from u")]
    [InlineData("begin; delete from t")]
    [InlineData("prepare transaction 'a'")]
    [InlineData("rollback to savepoint a")]
    [InlineData(" -- nothing")]
    public void The_transaction_cant_be_ended_from_inside(string sql) => Assert.Throws<InvalidOperationException>(() => SqlBatch.Statements(sql));
}
