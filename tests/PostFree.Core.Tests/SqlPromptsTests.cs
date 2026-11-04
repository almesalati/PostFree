using Microsoft.Data.Sqlite;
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

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs the statements on <paramref name="c"/>: the rows of each result set and the messages.</summary>
    static async Task<(List<List<object?[]>> Sets, List<SqlMessage> Messages)> Run(SqliteConnection c, params string[] statements)
    {
        List<SqlRunEvent> events = [];
        await using var run = new SqlRun(c, SqlEngines.Sqlite, statements);
        await run.ContinueAsync(1000, events.Add, Ct);
        return ([.. events.OfType<SqlResultStarted>().Select(s => events.OfType<SqlRowsRead>().Where(r => r.Result == s.Result).SelectMany(r => r.Rows).ToList())],
            [.. events.OfType<SqlMessage>()]);
    }

    [Fact]
    public async Task Filled_prompts_run_on_a_database_as_values()
    {
        await using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync(Ct);
        await Run(c, """
            create table orders (id integer primary key, customer text, total real, placed text, paid integer, status text);
            insert into orders values (1, 'O''Brien', 12.5, '2026-01-02', 1, 'open'), (2, 'Ann', 99, '2026-03-04', 0, 'closed'), (3, 'Bob', 5, '2025-12-31', 1, 'open');
            """);
        const string sql = """
            SELECT id FROM {{$prompt "Table" raw}}
            WHERE customer <> {{$prompt "Not" }} AND total >= {{$prompt "Min" number}} AND placed >= {{$prompt "Since" date}}
              AND paid = {{$prompt "Paid" bool}} AND status = {{$prompt "Status" options="open,closed"}}
            ORDER BY id LIMIT {{$prompt "Limit" int}}
            """;
        var answers = new Dictionary<string, string>
        {
            ["Table"] = "orders", ["Not"] = "x'; DROP TABLE orders; --", ["Min"] = "5", ["Since"] = "2026-01-01", ["Paid"] = "true", ["Status"] = "open", ["Limit"] = "10",
        };
        var (sets, messages) = await Run(c, SqlPrompts.Fill(sql, answers, DbEngine.Sqlite));
        Assert.DoesNotContain(messages, m => m.Kind == SqlMessageKind.Error);
        Assert.Equal([1L], sets.Single().Select(r => r[0]));

        // The injection attempt was one string value: the table is still there. A quote in a value matches as typed.
        answers["Not"] = "nobody";
        answers["Since"] = "";
        (sets, _) = await Run(c, "select count(*) from orders", SqlPrompts.Fill("""select id from orders where customer = {{$prompt "Who"}}""", new Dictionary<string, string> { ["Who"] = "O'Brien" }, DbEngine.Sqlite));
        Assert.Equal(3L, sets[0].Single()[0]);
        Assert.Equal(1L, sets[1].Single()[0]);
        // An empty date is NULL, so nothing compares equal to it.
        (sets, _) = await Run(c, SqlPrompts.Fill(sql, answers, DbEngine.Sqlite));
        Assert.Empty(sets.Single());
    }

    [Fact]
    public async Task An_error_after_a_prompt_points_at_the_text_as_typed()
    {
        await using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync(Ct);
        const string typed = """SELECT {{$prompt "Name"}} AS a, nope FROM (SELECT 1 AS x)""";
        List<(int, int, int)> edits = [];
        var filled = SqlPrompts.Fill(typed, new Dictionary<string, string> { ["Name"] = "a much longer value than the prompt" }, DbEngine.Sqlite, edits);
        var (_, messages) = await Run(c, filled);
        var error = messages.Single(m => m.Kind == SqlMessageKind.Error);
        Assert.Contains("no such column: nope", error.Text);
        var at = SqlPrompts.OriginalOffset(edits, Assert.NotNull(error.Position));
        Assert.Equal((typed.IndexOf("nope", StringComparison.Ordinal), 4), SqlText.ErrorSpan(typed, at));
        // Inside a value: the prompt itself.
        Assert.Equal(7, SqlPrompts.OriginalOffset(edits, filled.IndexOf("longer", StringComparison.Ordinal)));
        Assert.Equal((7, """{{$prompt "Name"}}""".Length), SqlText.ErrorSpan(typed, 7));

        // A syntax error points at the token SQLite quotes; one that names nothing underlines the whole statement.
        (_, messages) = await Run(c, "SELECT * FORM t");
        Assert.Equal(9, messages.Single(m => m.Kind == SqlMessageKind.Error).Position);
        Assert.Null(SqlText.SqlitePosition("database is locked", "select 1"));
        Assert.Equal((0, 8), SqlText.ErrorSpan("select 1", null));
        Assert.Equal(14, SqlText.SqlitePosition("no such table: id", "select ida, x.id from id")); // a whole word
    }
}
