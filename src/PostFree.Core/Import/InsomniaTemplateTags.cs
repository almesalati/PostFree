using System.Text;
using System.Text.RegularExpressions;

namespace PostFree.Core.Import;

/// <summary>
/// Insomnia template tags that have a dynamic-variable equivalent: <c>{% faker 'randomEmail' %}</c> → <c>{{$randomEmail}}</c>,
/// <c>{% now 'iso-8601' %}</c> / <c>'millis'</c> / <c>'unix'</c> / <c>'custom', 'YYYY-MM-DD'</c> → <c>{{$now …}}</c>,
/// <c>{% uuid 'v4' %}</c> → <c>{{$uuid}}</c>, <c>{% prompt 'Title', 'Label', 'default', 'storageKey', true, true %}</c> →
/// <c>{{$prompt "Label" default="default" secret remember}}</c>. Other tags are left as text.
/// </summary>
static partial class InsomniaTemplateTags
{
    public static string Map(string text) => text.Contains("{%", StringComparison.Ordinal) ? TagPattern().Replace(text, Replace) : text;

    static string Replace(Match m)
    {
        var args = ArgPattern().Matches(m.Groups[2].Value)
            .Select(a => a.Groups[1].Success ? a.Groups[1].Value : a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Value).ToList();
        var first = args.Count > 0 ? args[0] : "";
        return m.Groups[1].Value switch
        {
            "faker" when first.Length > 0 => "{{$" + first + "}}",
            // NOTE: v1 (MAC + time) has no equivalent; it becomes a random v4.
            "uuid" => "{{$uuid}}",
            "now" => first switch
            {
                "millis" => "{{$now unixms}}",
                "unix" => "{{$now unix}}",
                "custom" when args.Count > 1 && args[1].Length > 0 => "{{$now \"" + MomentToDotNet(args[1]) + "\"}}",
                _ => "{{$now iso}}",
            },
            "prompt" => Prompt(args),
            _ => m.Value,
        };
    }

    /// <summary>Insomnia's argument order: title, label, default value, storage key, mask text, save last value. The label falls back
    /// to the title. NOTE: the storage key is dropped; remembered answers are keyed by label.</summary>
    static string Prompt(List<string> a)
    {
        string Arg(int i) => i < a.Count ? a[i] : "";
        static string Q(string s) => s.Contains('"', StringComparison.Ordinal) ? "'" + s + "'" : "\"" + s + "\"";
        var label = Arg(1).Length > 0 ? Arg(1) : Arg(0).Length > 0 ? Arg(0) : Http.Prompts.DefaultLabel;
        return "{{$prompt " + Q(label) + (Arg(2).Length > 0 ? " default=" + Q(Arg(2)) : "")
            + (Arg(4) == "true" ? " secret" : "") + (Arg(5) == "true" ? " remember" : "") + "}}";
    }

    /// <summary>
    /// The common moment.js tokens in .NET terms (YYYY → yyyy, DD → dd, SSS → fff, A → tt, Z → zzz, [text] → 'text').
    /// NOTE: rarer tokens (Do, DDDD, X, Q, w) are copied unchanged.
    /// </summary>
    internal static string MomentToDotNet(string format)
    {
        var sb = new StringBuilder(format.Length + 4);
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if (c == '[')
            {
                var end = format.IndexOf(']', i + 1);
                if (end < 0) end = format.Length;
                sb.Append('\'').Append(format, i + 1, end - i - 1).Append('\'');
                i = end;
                continue;
            }
            sb.Append(c switch
            {
                'Y' => "y",
                'D' => "d",
                'S' => "f",
                'A' or 'a' => "tt",
                'Z' => "zzz",
                _ => c.ToString(),
            });
            if (c is 'Z' or 'A' or 'a') while (i + 1 < format.Length && format[i + 1] == c) i++; // ZZ, AA: one token
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"\{%\s*(faker|now|uuid|prompt)\b(.*?)%\}")]
    private static partial Regex TagPattern();

    /// <summary>A quoted argument, or a bare boolean (prompt's mask / save flags).</summary>
    [GeneratedRegex(@"'([^']*)'|""([^""]*)""|\b(true|false)\b")]
    private static partial Regex ArgPattern();
}
