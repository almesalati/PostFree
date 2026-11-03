using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>The SQL formatter: clauses, nesting, select lists, CASE, literals and comments, keyword case, idempotence.</summary>
public sealed class SqlFormatTests
{
    static void Formats(string input, string expected, bool? upper = true)
    {
        expected = expected.ReplaceLineEndings("\n");
        var once = SqlText.Format(input, upper);
        Assert.Equal(expected, once);
        Assert.Equal(once, SqlText.Format(once, upper)); // idempotent
    }

    [Fact]
    public void Clauses_on_their_own_lines_and_literals_kept()
    {
        Formats("select a,count(*) as n from t left join u on u.id=t.uid where a='select from where' and b between 1 and 2 group by a order by n desc limit 5; update \"T\" set x = 1",
            """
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
            """);
    }

    [Fact]
    public void A_subquery_is_indented_inside_its_parentheses()
    {
        Formats("select id from users where id in (select user_id from orders where total > 10) and email like '%@x'",
            """
            SELECT id
            FROM users
            WHERE id IN (
              SELECT user_id
              FROM orders
              WHERE total > 10
            )
              AND email LIKE '%@x';
            """);
        Formats("select * from a where x in (select y from b where z in (select w from c))",
            """
            SELECT *
            FROM a
            WHERE x IN (
              SELECT y
              FROM b
              WHERE z IN (
                SELECT w
                FROM c
              )
            );
            """);
        Formats("select s.n from (select count(*) n from orders) s join users u on u.id = s.n",
            """
            SELECT s.n
            FROM (
              SELECT count(*) n
              FROM orders
            ) s
            JOIN users u ON u.id = s.n;
            """);
    }

    [Fact]
    public void Cte_bodies_are_indented_one_per_line()
    {
        Formats("with recursive recent as (select * from orders where total > 1), top as (select user_id from recent) select * from top",
            """
            WITH RECURSIVE recent AS (
              SELECT *
              FROM orders
              WHERE total > 1
            ),
            top AS (
              SELECT user_id
              FROM recent
            )
            SELECT *
            FROM top;
            """);
    }

    [Fact]
    public void A_long_select_list_takes_one_item_per_line()
    {
        Formats("select u.id, u.email, u.created_at, o.total, o.user_id, coalesce(o.note, 'none') as note from users u join orders o on o.user_id = u.id and o.total > 0",
            """
            SELECT
              u.id,
              u.email,
              u.created_at,
              o.total,
              o.user_id,
              coalesce(o.note, 'none') AS note
            FROM users u
            JOIN orders o ON o.user_id = u.id
              AND o.total > 0;
            """);
        Formats("select distinct on (a) a, b from t", "SELECT DISTINCT ON (a) a, b\nFROM t;");
    }

    [Fact]
    public void Case_indents_when_and_else_with_end_under_case()
    {
        Formats("select case when a = 1 then 'one' when a = 2 then 'two' else 'many' end as label, b from t",
            """
            SELECT
              CASE
                WHEN a = 1 THEN 'one'
                WHEN a = 2 THEN 'two'
                ELSE 'many'
              END AS label,
              b
            FROM t;
            """);
        Formats("select * from t where case when a and b then 1 else 0 end = 1 and c",
            """
            SELECT *
            FROM t
            WHERE CASE
                WHEN a AND b THEN 1
                ELSE 0
              END = 1
              AND c;
            """);
    }

    [Fact]
    public void Comments_strings_and_dollar_quotes_are_kept_exactly()
    {
        Formats("-- header\nselect a, /* inline */ b from t where s = 'it''s -- not a comment' and body = $fn$ select  1;  $fn$; -- trailing\n",
            """
            -- header
            SELECT a, /* inline */ b
            FROM t
            WHERE s = 'it''s -- not a comment'
              AND body = $fn$ select  1;  $fn$;

            -- trailing
            """);
        Formats("select a, -- first\n b from t", "SELECT\n  a,\n  -- first\n  b\nFROM t;");
        Formats("select 1 -- one", "SELECT 1;\n\n-- one"); // a comment after the last statement goes below it
    }

    [Fact]
    public void Keyword_case_upper_lower_or_as_typed()
    {
        Formats("Select a From t where X = 1", "Select a\nFrom t\nwhere X = 1;", upper: null);
        Formats("SELECT A FROM T", "select A\nfrom T;", upper: false);
        Formats("select t.type from t", "SELECT t.type\nFROM t;"); // a column named like a keyword
    }

    [Fact]
    public void Operators_and_parameters_stay_whole()
    {
        Formats("select a>=1, b<>2, c||d, j->>'k', -1, x = -2, $1, ? from t where y = @p",
            "SELECT a >= 1, b <> 2, c || d, j ->> 'k', -1, x = -2, $1, ?\nFROM t\nWHERE y = @p;");
    }

    [Fact]
    public void Keywords_that_do_not_start_a_clause_stay_inline()
    {
        Formats("select a is distinct from b, now()::timestamp with time zone from t for update",
            "SELECT a IS DISTINCT FROM b, now()::timestamp WITH time zone\nFROM t FOR UPDATE;");
        Formats("create or replace view v as select 1 union all select 2",
            "CREATE OR REPLACE VIEW v AS\nSELECT 1\nUNION ALL\nSELECT 2;");
        Formats("insert into t (a, b) values (1, 2) on conflict (a) do update set b = excluded.b returning *",
            """
            INSERT INTO t (a, b)
            VALUES (1, 2)
            ON CONFLICT (a) DO UPDATE
            SET b = excluded.b
            RETURNING *;
            """);
        Formats("select sum(x) filter (where y > 1) over (partition by a order by b) from t",
            "SELECT sum(x) FILTER (WHERE y > 1) OVER (PARTITION BY a ORDER BY b)\nFROM t;");
    }

    [Fact]
    public void Formatting_formatted_sql_changes_nothing()
    {
        string[] samples =
        [
            "select (select max(total) from orders o where o.user_id = u.id) as m, u.* from users u where exists (select 1 from x where case when a then b end) order by 1",
            "with a as (select 1), b(x) as not materialized (values (1), (2)) select * from a, b where a.x between 1 and 2 and b.x = 1 or b.x is null",
            "delete from t using u where t.id = u.id returning t.*; insert into t default values; select coalesce((select 1), 0)",
            "create trigger tr after insert on a begin insert into b values (1); update c set x = case when 1 then 2 end; end",
            "select\n  a -- c\n, b from (select 1 a, 2 b) s /* tail */",
            "select (1",
        ];
        foreach (var sql in samples)
        {
            var once = SqlText.Format(sql);
            Assert.Equal(once, SqlText.Format(once));
            Assert.Equal(SqlText.Format(sql, false), SqlText.Format(SqlText.Format(sql, false), false));
        }
    }
}
