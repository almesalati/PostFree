using System.Globalization;
using System.Text;
using PostFree.Core.Http;

namespace PostFree.Core.Sql;

/// <summary>
/// <c>{{$prompt}}</c> in a SQL query: asked when it runs, then written into the statement as a literal of the prompt's type, quoted
/// and escaped for the engine, so an answer is always a value and never SQL (except a <see cref="PromptType.Raw"/> prompt, which is
/// inserted as typed, for names such as a table). Empty answers are NULL, except text and list ones (an empty string) and raw ones (nothing).
/// </summary>
public static class SqlPrompts
{
    /// <summary>Every distinct prompt in <paramref name="sql"/>. SQL prompts can always be remembered (except secret ones).</summary>
    public static IReadOnlyList<PromptField> Find(string sql) =>
        [.. Prompts.Find(sql).Select(f => f.Secret || f.Remember ? f : f with { Remember = true })];

    /// <summary><paramref name="sql"/> with each prompt replaced by its answer's literal. Throws <see cref="FormatException"/> naming the
    /// prompt when an answer doesn't fit its type.</summary>
    public static string Fill(string sql, IReadOnlyDictionary<string, string> answers, DbEngine engine)
    {
        if (!sql.Contains(Prompts.Name, StringComparison.OrdinalIgnoreCase)) return sql;
        return VariableContext.VarPattern().Replace(sql, m =>
            Prompts.Parse(m.Value[2..^2]) is { } field ? Literal(field, answers.GetValueOrDefault(field.Label) ?? "", engine) : m.Value);
    }

    /// <summary><paramref name="value"/> as a SQL literal of <paramref name="field"/>'s type.</summary>
    public static string Literal(PromptField field, string value, DbEngine engine)
    {
        if (Prompts.Validate(field, value) is { } error) throw new FormatException($"{field.Label}: {error}.");
        var pg = engine == DbEngine.Postgres;
        if (value.Length == 0)
            return field.Type switch { PromptType.Text or PromptType.List => "''", PromptType.Raw => "", _ => "NULL" };
        return field.Type switch
        {
            PromptType.Raw => value,
            PromptType.Number => decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            PromptType.Integer => long.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            PromptType.Boolean => value == "true" ? pg ? "TRUE" : "1" : pg ? "FALSE" : "0",
            PromptType.Date => pg ? $"DATE '{value}'" : $"'{value}'",
            PromptType.DateTime => DateTimeLiteral(value, pg),
            _ => Quote(value, pg),
        };
    }

    static string DateTimeLiteral(string value, bool pg)
    {
        var at = DateTime.ParseExact(value, Prompts.DateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None)
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return pg ? $"TIMESTAMP '{at}'" : $"'{at}'";
    }

    /// <summary>A string literal: quotes doubled; on PostgreSQL a value with a backslash is an escape string (<c>E'…'</c>) with the
    /// backslashes doubled too, so it reads the same whatever <c>standard_conforming_strings</c> is.</summary>
    public static string Quote(string value, bool postgres)
    {
        var escaped = new StringBuilder(value.Length + 2);
        var backslash = postgres && value.Contains('\\');
        escaped.Append(backslash ? "E'" : "'");
        foreach (var c in value)
        {
            if (c == '\'') escaped.Append('\'');
            else if (backslash && c == '\\') escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.Append('\'').ToString();
    }
}
