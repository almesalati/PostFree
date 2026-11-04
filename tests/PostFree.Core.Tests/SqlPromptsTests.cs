using PostFree.Core.Http;
using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

public sealed class SqlPromptsTests
{
    [Fact]
    public void Prompts_take_a_type_options_and_are_remembered_in_sql()
    {
        Assert.Equal(new PromptField("Since", null, false, false, PromptType.Date), Prompts.Parse("""$prompt "Since" date"""));
        Assert.Equal(PromptType.Integer, Prompts.Parse("""$prompt "Limit" type=int default=10""")!.Type);
        var list = Prompts.Parse("""$prompt "Status" options="a, b,c" """)!;
        Assert.Equal(PromptType.List, list.Type);
        Assert.Equal(["a", "b", "c"], list.Choices);
        Assert.Equal("date", Prompts.Parse("$prompt date")!.Label); // a bare first word is still the label

        var fields = SqlPrompts.Find("""SELECT * FROM t WHERE a = {{$prompt "A"}} AND b = {{$prompt "Token" secret}} AND a2 = {{$prompt "A"}}""");
        Assert.Equal(["A", "Token"], fields.Select(f => f.Label));
        Assert.True(fields[0].Remember);
        Assert.False(fields[1].Remember); // secrets are never remembered
    }

    [Fact]
    public void Answers_become_literals_of_their_type_and_never_sql()
    {
        const string sql = """
            SELECT * FROM {{$prompt "Table" raw}} WHERE name = {{$prompt "Name"}} AND n > {{$prompt "N" number}} AND d >= {{$prompt "D" date}}
              AND ok = {{$prompt "Ok" bool}} AND at < {{$prompt "At" datetime}} AND s = {{$prompt "S" options="x,y"}} AND m = {{$prompt "Missing" int}}
            """;
        var answers = new Dictionary<string, string>
        {
            ["Table"] = "orders", ["Name"] = @"O'Brien\x", ["N"] = "12.50", ["D"] = "2026-01-02", ["Ok"] = "true", ["At"] = "2026-01-02 03:04", ["S"] = "y",
        };

        Assert.Equal("""
            SELECT * FROM orders WHERE name = E'O''Brien\\x' AND n > 12.50 AND d >= DATE '2026-01-02'
              AND ok = TRUE AND at < TIMESTAMP '2026-01-02 03:04:00' AND s = 'y' AND m = NULL
            """, SqlPrompts.Fill(sql, answers, DbEngine.Postgres));
        Assert.Equal("""
            SELECT * FROM orders WHERE name = 'O''Brien\x' AND n > 12.50 AND d >= '2026-01-02'
              AND ok = 1 AND at < '2026-01-02 03:04:00' AND s = 'y' AND m = NULL
            """, SqlPrompts.Fill(sql, answers, DbEngine.Sqlite));

        // An injection attempt stays one string value.
        Assert.Equal("SELECT 'x''; DROP TABLE t; --'", SqlPrompts.Fill("""SELECT {{$prompt "V"}}""", new Dictionary<string, string> { ["V"] = "x'; DROP TABLE t; --" }, DbEngine.Sqlite));
        // A value that doesn't fit its type is refused, naming the prompt.
        var error = Assert.Throws<FormatException>(() => SqlPrompts.Fill("""SELECT {{$prompt "N" number}}""", new Dictionary<string, string> { ["N"] = "1; DROP" }, DbEngine.Postgres));
        Assert.StartsWith("N:", error.Message);
        Assert.Equal("SELECT 1", SqlPrompts.Fill("SELECT 1", answers, DbEngine.Postgres));
    }
}
