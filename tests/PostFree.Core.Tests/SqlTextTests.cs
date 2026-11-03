using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>SQL text: statement splitting, the statement at the caret, destructive statements and quoting (formatting: SqlFormatTests; autocomplete: SqlCompletionsTests).</summary>
public sealed class SqlTextTests
{
    static List<string> Split(string sql) => [.. SqlText.Split(sql).Select(s => sql.Substring(s.Start, s.Length))];

    [Fact]
    public void Splits_on_top_level_semicolons_only()
    {
        Assert.Equal(["select 1", "select 'a;b'", "select \"x;y\" from t"], Split("select 1; select 'a;b';\n select \"x;y\" from t;"));
        Assert.Equal(["select $$ a; b $$", "select $fn$ ; $fn$ || 'it''s;'"], Split("select $$ a; b $$; select $fn$ ; $fn$ || 'it''s;';"));
        Assert.Equal(["select E'it\\'s; ok'", "select 2"], Split("select E'it\\'s; ok'; select 2"));
        Assert.Equal(["select 1 -- a; comment", "select /* x; /* nested; */ y */ 2"], Split("select 1 -- a; comment\n; select /* x; /* nested; */ y */ 2;"));
        Assert.Empty(Split("  ; -- only a comment\n ;"));
        Assert.Equal(["select $1, $2 from t where a = $1"], Split("select $1, $2 from t where a = $1;"));
        var trigger = "create trigger t after insert on a begin insert into b values (1); update c set x = case when 1 then 2 end; end";
        Assert.Equal([trigger, "select 1"], Split(trigger + "; select 1"));
    }

    [Fact]
    public void Statement_at_caret_takes_the_one_just_typed_in_blank_space()
    {
        const string sql = "select 1;\n\nselect 2;\n";
        Assert.Equal((0, 8), SqlText.StatementAt(sql, 3));
        Assert.Equal((0, 8), SqlText.StatementAt(sql, 9)); // right after the semicolon
        Assert.Equal((11, 8), SqlText.StatementAt(sql, 11));
        Assert.Equal((11, 8), SqlText.StatementAt(sql, sql.Length));
        Assert.Null(SqlText.StatementAt("  ", 1));
    }

    [Fact]
    public void Destructive_statements_are_recognised()
    {
        Assert.True(SqlText.IsDestructive("drop table t"));
        Assert.True(SqlText.IsDestructive("TRUNCATE t"));
        Assert.True(SqlText.IsDestructive("delete from t"));
        Assert.True(SqlText.IsDestructive("update t set a = (select 1 from u where x)"));
        Assert.False(SqlText.IsDestructive("delete from t where id = 1"));
        Assert.False(SqlText.IsDestructive("-- drop\nselect 1"));
        Assert.Equal("select a\nfrom t;", SqlText.Format("SELECT a FROM t", upper: false));
    }

    [Fact]
    public void Quotes_identifiers_per_dialect()
    {
        Assert.Equal("users", SqlText.QuotePostgres("users"));
        Assert.Equal("\"Users\"", SqlText.QuotePostgres("Users"));
        Assert.Equal("\"order\"", SqlText.QuotePostgres("order"));
        Assert.Equal("\"a\"\"b\"", SqlText.QuotePostgres("a\"b"));
        Assert.Equal("Users", SqlText.QuoteSqlite("Users"));
        Assert.Equal("\"my table\"", SqlText.QuoteSqlite("my table"));
        Assert.Equal("O'Brien", SqlText.Unquote("O'Brien"));
        Assert.Equal("My \"T\"", SqlText.Unquote("\"My \"\"T\"\"\""));
        Assert.Equal("'it''s'", SqlText.Literal("it's"));
        Assert.Equal("NULL", SqlText.Literal(null));
    }
}
