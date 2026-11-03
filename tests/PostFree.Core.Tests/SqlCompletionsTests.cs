using System.Diagnostics;
using PostFree.Core.Scripting;
using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>Schema-aware SQL autocomplete: aliases, schemas, CTEs, derived tables, nested scopes and DML targets.</summary>
public sealed class SqlCompletionsTests
{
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

    static List<string> Columns(CompletionResult r) => [.. r.Items.Where(i => i.Kind == CompletionKind.Column).Select(i => i.Label)];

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
        var cte = "with x as (select TrackId as id from Track) select x. from x";
        Assert.Equal(["id"], Labels(SqlCompletions.Complete(sqlite, cte, cte.Length - 7)));
    }

    // ---- CTEs ----

    [Fact]
    public void A_cte_is_a_table_source_first_after_from()
    {
        var r = At("with recent as (select id from orders) select * from |");
        Assert.Equal("recent", r.Items[0].Label);
        Assert.Equal("cte", r.Items[0].Signature);
        Assert.Contains("users", Labels(r));
        Assert.Equal("recent", At("with recent as (select 1) select * from users join rec|").Items[0].Label);
    }

    [Fact]
    public void Cte_columns_come_from_its_select_list()
    {
        Assert.Equal(["id", "mail", "n", "total"], Columns(At("with r as (select u.id, email as mail, count(*) n, o.total from users u join orders o on true) select r.| from r")));
        Assert.Equal(["a", "b"], Columns(At("with r as (select 1 as a, 'x' b, now()) select r.| from r"))); // no name for now()
        Assert.Equal(["id", "email", "CreatedAt"], Columns(At("with r as (select distinct on (u.id) u.* from users u) select r.| from r")));
        Assert.Equal(["id", "user_id", "total"], Columns(At("with r as (select * from orders) select x.| from r x")));
    }

    [Fact]
    public void An_explicit_column_list_names_the_cte_columns()
    {
        Assert.Equal(["a", "b"], Columns(At("with x(a, b) as (select id, email from users) select x.| from x")));
        var r = At("with x(a, b) as (select 1, 2) select | from x");
        Assert.Equal(["a", "b"], r.Items.Take(2).Select(i => i.Label));
        Assert.Equal(["k"], Columns(At("with \"Q\"(k) as materialized (select 1) select q.| from \"Q\" q")));
    }

    [Fact]
    public void Several_ctes_see_the_ones_before_them()
    {
        const string sql = "with a as (select id from users), b as (select a.id, 2 as two from a) select b.| from b";
        Assert.Equal(["id", "two"], Columns(At(sql)));
        Assert.Equal(["id"], Columns(At("with a as (select id from users), b as (select a.| from a) select 1")));
    }

    [Fact]
    public void Recursive_cte_sees_itself_and_a_plain_one_sees_the_table_it_shadows()
    {
        var r = At("with recursive t(n) as (select 1 union all select n + 1 from t where |) select * from t");
        Assert.Equal("n", r.Items[0].Label);
        Assert.Equal(["n", "depth"], Columns(At("with recursive t as (select 1 as n, 0 depth union all select n + 1, depth + 1 from t) select t.| from t")));
        Assert.Equal(["id", "email", "CreatedAt"], Columns(At("with users as (select id from users where |) select 1"))); // the table
        Assert.Equal(["id"], Columns(At("with users as (select id from users) select users.| from users"))); // the CTE
    }

    // ---- Derived tables and nested scopes ----

    [Fact]
    public void A_derived_table_offers_the_subquerys_output_columns()
    {
        Assert.Equal(["id", "amount"], Columns(At("select s.| from (select id, total as amount from orders) as s")));
        Assert.Equal(["id", "amount"], Columns(At("select s.| from (select id, total amount from orders) s join users u on true")));
        Assert.Equal(["num", "label"], Columns(At("select v.| from (values (1, 'a')) v(num, label)")));
        var r = At("select | from (select id, total from orders) s");
        Assert.Equal(["id", "total"], r.Items.Take(2).Select(i => i.Label));
        Assert.Contains(r.Items, i => i.Label == "s" && i.Signature == "subquery");
        Assert.Equal(["k"], Columns(At("select * from (with c as (select 1 as k) select k from c) s where s.|")));
        Assert.Equal(["x"], Columns(At("select * from users u cross join lateral (select u.id as x) l where l.|")));
    }

    [Fact]
    public void Inside_a_subquery_its_own_tables_and_the_outer_aliases()
    {
        var r = At("select * from users u where exists (select 1 from orders o where o.user_id = u.id and |)");
        Assert.Contains("total", Columns(r));
        Assert.DoesNotContain("email", Columns(r)); // the outer table's columns go through its alias
        Assert.Contains(r.Items, i => i.Label == "u" && i.Kind == CompletionKind.Table);
        Assert.Equal("user_id", r.Items.Single(i => i.Label == "user_id").Insert); // one table here: unqualified
        Assert.Contains("email", Columns(At("select * from users u where exists (select 1 from orders o where u.|)"))); // correlated
        Assert.Equal(["id", "user_id", "total"], Columns(At("select (select max(|) from orders) from users")));
        Assert.Contains("email", Columns(At("select (select max(total) from orders), | from users")));
    }

    [Fact]
    public void A_from_list_goes_on_after_a_subquery()
    {
        Assert.Contains("users", Labels(At("select * from (select 1 from orders where true) a, |")));
        Assert.Equal(["id", "user_id", "total"], Columns(At("select * from (select 1 from users) a, orders where orders.|")));
        Assert.DoesNotContain(At("select count(a, |) from users").Items, i => i.Kind == CompletionKind.Table && i.Label == "orders");
    }

    [Fact]
    public void Quoted_and_schema_qualified_names_and_aliases()
    {
        Assert.Equal(["number", "amount"], Columns(At("select i.| from sales.invoices i")));
        Assert.Equal(["number", "amount"], Columns(At("select i.| from \"sales\".\"invoices\" as i")));
        Assert.Contains("email", Columns(At("select \"U\".| from users \"U\"")));
        Assert.Contains("total", Columns(At("select orders.| from public.orders")));
        Assert.Equal("\"My T\".id", At("select | from users \"My T\" join orders o on true").Items.First(i => i.Label == "id").Insert);
    }

    // ---- JOIN and DML ----

    [Fact]
    public void Join_using_takes_bare_column_names()
    {
        var r = At("select * from users join orders using (|)");
        Assert.Equal("id", r.Items.First(i => i.Label == "id").Insert);
        Assert.Equal("u.id", At("select * from users u join orders o on o.user_id = |").Items.First(i => i.Label == "id").Insert);
    }

    [Fact]
    public void Insert_column_list_offers_only_the_targets_columns()
    {
        Assert.Equal(["id", "user_id", "total"], Labels(At("insert into orders (|) values (1, 2, 3)")));
        Assert.Equal(["user_id"], Labels(At("insert into orders (id, us|")));
        Assert.Equal(["number", "amount"], Labels(At("insert into sales.invoices (|)")));
        Assert.Contains("users", Labels(At("insert into |")));
    }

    [Fact]
    public void Update_delete_and_returning_offer_the_targets_columns()
    {
        Assert.Equal(["id", "user_id", "total"], Columns(At("update orders set | = 1")));
        Assert.Contains("email", Columns(At("update users u set email = 'x' where u.|")));
        Assert.Contains("total", Columns(At("delete from orders where |")));
        Assert.Contains("email", Columns(At("delete from orders o using users u where u.|")));
        Assert.Contains("users", Labels(At("delete from orders using |")));
        Assert.Equal(["id", "user_id", "total"], Columns(At("insert into orders (total) values (1) returning |")));
        Assert.Equal(["id", "email", "CreatedAt"], Columns(At("update users set email = '' returning |")));
        Assert.Equal(["id", "user_id", "total"], Columns(At("with d as (delete from orders where | returning *) select 1")));
    }

    [Fact]
    public void Comments_do_not_change_the_scopes()
    {
        Assert.Equal(["id"], Columns(At("with c as (select id /* pk */ from users) -- note\nselect c.| from c")));
    }

    [Fact]
    public void Completes_in_a_long_script_quickly()
    {
        const string line = "with r as (select u.id, u.email, (select count(*) from orders o where o.user_id = u.id) n from users u) select r.id, r.n from r join orders o using (id) where r.n > 1;\n";
        var head = string.Concat(Enumerable.Repeat(line, 1000));
        var text = head + "with r as (select u.id, u.email from users u) select r. from r join orders o on o.user_id = r.id;\n" + head;
        var caret = head.Length + "with r as (select u.id, u.email from users u) select r.".Length;
        Assert.Equal(["id", "email"], Labels(SqlCompletions.Complete(Schema, text, caret)));
        const int runs = 20;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < runs; i++) SqlCompletions.Complete(Schema, text, caret);
        var ms = sw.Elapsed.TotalMilliseconds / runs;
        TestContext.Current.TestOutputHelper?.WriteLine($"PERF SQL completion in a 2,001-line script: {ms:0.00} ms");
        Assert.True(ms < 25, $"{ms:0.0} ms per completion");
    }
}
