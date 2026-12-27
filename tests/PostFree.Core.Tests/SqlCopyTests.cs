using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>Grid cells as SQL (INSERT, IN list) and the explorer's statement templates.</summary>
public sealed class SqlCopyTests
{
    static readonly ISqlEngine Pg = SqlEngines.For(DbEngine.Postgres), Lite = SqlEngines.For(DbEngine.Sqlite);
    static readonly string[] Headers = ["id", "Full name", "ok", "blob"];
    static readonly SqlKind[] Kinds = [SqlKind.Number, SqlKind.Text, SqlKind.Bool, SqlKind.Binary];

    [Fact]
    public void Rows_become_an_insert_with_escaped_values()
    {
        // PostgreSQL values arrive as text, SQLite's typed.
        Assert.Equal("""
            INSERT INTO "t" (id, "Full name", ok, blob) VALUES
                (1.50, 'O''Brien', TRUE, '\x0a'),
                (NULL, E'a\\\\b', FALSE, NULL /* too large: load the full value first */);
            """.ReplaceLineEndings("\n").Replace("\\\\\\\\", "\\\\"),
            SqlValues.ToInsert(Pg, "\"t\"", Headers, Kinds, [["1.50", "O'Brien", "t", new byte[] { 10 }], [null, "a\\b", "f", new SqlTruncated("x", 9)]], [0, 1, 2, 3]));
        Assert.Contains("(7, 'x', X'0A')".ToLowerInvariant(), SqlValues.ToInsert(Lite, "t", Headers, Kinds, [[7L, "x", null, new byte[] { 10 }]], [0, 1, 3]).ToLowerInvariant());
    }

    [Fact]
    public void A_text_that_is_not_a_number_is_quoted_even_in_a_number_column() =>
        Assert.Equal("'1; DROP TABLE t'", SqlValues.Literal("1; DROP TABLE t", SqlKind.Number, postgres: true));

    [Fact]
    public void An_in_list_has_each_value_once_and_no_nulls()
    {
        Assert.Equal("(1, 2)", SqlValues.ToInList(Pg, Kinds, [["1"], ["2"], ["1"], [null]], [0]));
        Assert.Equal("(NULL)", SqlValues.ToInList(Pg, Kinds, [[null]], [0]));
    }

    [Fact]
    public void Templates_ask_for_typed_values_and_always_have_a_where()
    {
        DbObject table = new(DbObjectKind.Table, "people", "public");
        DbColumn[] columns = [new("id", "integer", false, "nextval('x')", true), new("name", "text", false, null, false), new("born", "date", true, null, false)];
        Assert.Equal("INSERT INTO public.people (name, born)\nVALUES ({{$prompt \"name\"}}, {{$prompt \"born\" date}});", SqlTemplates.Build(Pg, table, columns, SqlTemplate.Insert));
        Assert.Equal("UPDATE public.people\nSET name = {{$prompt \"name\"}},\n    born = {{$prompt \"born\" date}}\nWHERE id = {{$prompt \"id\" int}};", SqlTemplates.Build(Pg, table, columns, SqlTemplate.Update));
        foreach (var t in Enum.GetValues<SqlTemplate>())
        {
            var sql = SqlTemplates.Build(Pg, table, columns, t);
            Assert.False(SqlText.IsDestructive(sql));
            Assert.Equal(System.Text.RegularExpressions.Regex.Count(sql, "prompt"), SqlPrompts.Find(sql).Count);
        }
    }
}
