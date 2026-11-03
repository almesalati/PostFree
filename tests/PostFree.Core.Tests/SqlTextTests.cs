using PostFree.Core.Scripting;
using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>SQL text: statement splitting, the statement at the caret, the formatter, quoting, and schema-aware autocomplete.</summary>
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
    public void Formats_clauses_on_their_own_lines_and_keeps_literals()
    {
        Assert.Equal("""
            SELECT a, count(*) AS n
            FROM t
            LEFT JOIN u ON u.id = t.uid
            WHERE a = 'select from where'
              AND b BETWEEN 1 AND 2
            GROUP BY a
            ORDER BY n DESC
            LIMIT 5;

            UPDATE "T"
            SET x = 1;
            """.ReplaceLineEndings("\n"),
            SqlText.Format("select a,count(*) as n from t left join u on u.id=t.uid where a='select from where' and b between 1 and 2 group by a order by n desc limit 5; update \"T\" set x = 1"));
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

    // ---- Autocomplete ----

    static readonly SqlSchema Schema = new(DbEngine.Postgres, ["public", "sales"],
    [
        new("public", "users", false, [new("id", "integer", false, null, true), new("email", "text", true, null, false), new("CreatedAt", "timestamp", true, null, false)]),
        new("public", "orders", false, [new("id", "integer", false, null, true), new("user_id", "integer", true, null, false), new("total", "numeric", true, null, false)]),
        new("sales", "invoices", false, [new("number", "text", false, null, true), new("amount", "numeric", true, null, false)]),
        new("public", "active_users", true, [new("id", "integer", true, null, false)]),
    ],
    [new("public", "order_total", "p_id integer")]);

    static CompletionResult At(string textWithCaret)
    {
        var caret = textWithCaret.IndexOf('|');
        return SqlCompletions.Complete(Schema, textWithCaret.Remove(caret, 1), caret);
    }

    static List<string> Labels(CompletionResult r) => [.. r.Items.Select(i => i.Label)];

    [Fact]
    public void Alias_dot_offers_that_tables_columns_quoted_as_needed()
    {
        var r = At("select u.| from users u join orders o on o.user_id = u.id");
        Assert.Equal(["CreatedAt", "email", "id"], Labels(r).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal("\"CreatedAt\"", r.Items.Single(i => i.Label == "CreatedAt").Insert);
        Assert.All(r.Items, i => Assert.Equal(CompletionKind.Column, i.Kind));
        Assert.Equal(["total", "user_id"], Labels(At("select o.| from users u join orders as o on true")).Where(l => l != "id").Order());
        Assert.Equal(["email"], Labels(At("select u.em| from users u")));
    }

    [Fact]
    public void After_from_tables_and_schemas_and_schema_dot_its_tables()
    {
        var r = At("select * from |");
        Assert.Contains("users", Labels(r));
        Assert.Contains("active_users", Labels(r));
        Assert.Equal("sales.invoices", r.Items.Single(i => i.Label == "invoices").Insert);
        Assert.Contains(r.Items, i => i.Label == "sales" && i.Kind == CompletionKind.Schema);
        Assert.Equal(["invoices"], Labels(At("select * from sales.|")).Where(l => l != "order_total"));
        Assert.Equal(["orders"], Labels(At("select * from users u, ord|")));
        Assert.Equal("users", Labels(At("update use|"))[0]); // then active_users (contains "use")
    }

    [Fact]
    public void Elsewhere_columns_of_referenced_tables_first_then_functions_and_keywords()
    {
        var r = At("select | from users u join orders o on o.user_id = u.id");
        Assert.Equal(CompletionKind.Column, r.Items[0].Kind);
        Assert.Equal("u.id", r.Items.First(i => i.Label == "id").Insert); // two tables have an id column: qualified
        Assert.Equal("email", r.Items.Single(i => i.Label == "email").Insert);
        Assert.Contains(r.Items, i => i.Label == "order_total" && i.Kind == CompletionKind.Function && i.Insert == "order_total()");
        Assert.Contains(r.Items, i => i.Label == "WHERE" && i.Kind == CompletionKind.Keyword);

        var typed = At("select * from users where em|");
        Assert.Equal("email", typed.Items[0].Label);
        Assert.Equal(26, typed.Start);
        Assert.Equal("where", At("select * from users wh|").Items.First(i => i.Kind == CompletionKind.Keyword).Insert); // the user's case
        Assert.Empty(At("select 'em|' from users").Items); // in a string
    }

    [Fact]
    public void Only_the_statement_at_the_caret_counts()
    {
        var r = At("select * from orders o;\nselect o.| from users o");
        Assert.Contains("email", Labels(r));
        Assert.DoesNotContain("total", Labels(r));
    }

    [Fact]
    public void Sqlite_names_need_no_schema()
    {
        var sqlite = new SqlSchema(DbEngine.Sqlite, ["main"], [new("main", "Track", false, [new("TrackId", "INTEGER", false, null, true), new("Name", "NVARCHAR(200)", false, null, false)])], []);
        var r = SqlCompletions.Complete(sqlite, "select * from t", 15);
        Assert.Equal("Track", Assert.Single(r.Items, i => i.Kind == CompletionKind.Table).Insert);
        Assert.Contains(SqlCompletions.Complete(sqlite, "select t. from Track t", 9).Items, i => i.Insert == "TrackId");
    }
}
