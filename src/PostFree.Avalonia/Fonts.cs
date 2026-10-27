using Avalonia.Media;
using SkiaSharp;

namespace PostFree.Desktop;

/// <summary>One row of the font picker: <see cref="Value"/> is what Preferences stores ("" = the default).</summary>
public sealed record FontEntry(string Name, string Value, bool IsMonospace, bool IsBundled = false)
{
    /// <summary>The row's own face; built when a row is realized, and loaded only when it renders.</summary>
    public FontFamily Family => field ??= Fonts.Family(Value, ligatures: false);
}

/// <summary>
/// Font families: the bundled JetBrains Mono (the app's default for the interface and for code), the fallback chain behind a chosen
/// font, and the installed families for the picker.
/// </summary>
public static class Fonts
{
    public const string Mono = "JetBrains Mono";
    public const string MonoNL = "JetBrains Mono NL";

    /// <summary>One asset folder per family (csproj), so the default NL family loads only its own files.</summary>
    static string Bundled(string family) => $"avares://PostFree.Avalonia/Assets/Fonts/{family.Replace(" ", "", StringComparison.Ordinal)}#{family}";

    /// <summary>The OS UI font after the bundled one: Segoe UI, Inter (registered by WithInterFont), or none on macOS, where
    /// Avalonia's default family is already the system font.</summary>
    static readonly string OsUi = OperatingSystem.IsWindows() ? ", Segoe UI" : OperatingSystem.IsLinux() ? ", fonts:Inter#Inter" : "";

    /// <summary>
    /// <paramref name="chosen"/> (empty = default) → bundled JetBrains Mono (the NL family unless <paramref name="ligatures"/>) → OS
    /// UI font → Avalonia's default. Text resolves to the first family that exists, so a chosen font that isn't installed (a
    /// settings file from another machine) falls back silently.
    /// </summary>
    public static string Chain(string chosen, bool ligatures)
    {
        var bundled = Bundled(ligatures ? Mono : MonoNL);
        var first = chosen.Trim() switch
        {
            "" => bundled,
            Mono or MonoNL => Bundled(chosen.Trim()), // the bundled copy, even when the family is also installed
            var name => name,
        };
        return first == bundled ? bundled + OsUi : $"{first}, {bundled}{OsUi}";
    }

    public static FontFamily Family(string chosen, bool ligatures) => new(Chain(chosen, ligatures));

    public static FontFamily Interface(Preferences p) => Family(p.InterfaceFont, p.FontLigatures);

    public static FontFamily Code(Preferences p) => Family(p.EditorFont, p.FontLigatures);

    /// <summary>The picker's fixed head: the default, then the bundled families.</summary>
    public static IReadOnlyList<FontEntry> Head { get; } =
    [
        new($"Default ({Mono})", "", IsMonospace: true),
        new(Mono, Mono, IsMonospace: true, IsBundled: true),
        new(MonoNL, MonoNL, IsMonospace: true, IsBundled: true),
    ];

    static Task<IReadOnlyList<FontEntry>>? _all;

    /// <summary>
    /// <see cref="Head"/> then the installed families by name: enumerated (and classified monospace or not) once, on the pool, on
    /// first use (the Preferences window), never at startup. UI thread only.
    /// </summary>
    public static Task<IReadOnlyList<FontEntry>> All => _all ??= Task.Run(Enumerate);

    static IReadOnlyList<FontEntry> Enumerate()
    {
        string[] names;
        try { names = [.. FontManager.Current.SystemFonts.Select(f => f.Name)]; }
        catch (InvalidOperationException) { return Head; } // no font manager
        return
        [
            .. Head,
            .. names.Where(n => n is not (Mono or MonoNL)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
                .Select(n => new FontEntry(n, n, IsMonospace(n))),
        ];
    }

    /// <summary>
    /// The face's fixed-pitch flag, or equal advances for narrow and wide letters (fonts that don't set the flag). Reads metrics
    /// through Skia and disposes the face, so classifying every installed family doesn't keep them all in Avalonia's font cache.
    /// </summary>
    static bool IsMonospace(string family)
    {
        using var face = SKFontManager.Default.MatchFamily(family);
        if (face is null) return false;
        if (face.IsFixedPitch) return true;
        if (!face.ContainsGlyphs("iM")) return false; // symbol fonts: missing glyphs share one width
        using var font = new SKFont(face, 12);
        return font.MeasureText("i") == font.MeasureText("M");
    }

    /// <summary>The rows matching <paramref name="query"/> (any part of the name, case-insensitive), monospace ones only if asked.</summary>
    public static List<FontEntry> Filter(IEnumerable<FontEntry> all, string? query, bool monospaceOnly)
    {
        var q = query?.Trim() ?? "";
        return [.. all.Where(f => (!monospaceOnly || f.IsMonospace) && (q.Length == 0 || f.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))];
    }

    /// <summary>False for a stored font that is neither the default, bundled nor in <paramref name="all"/>.</summary>
    public static bool IsAvailable(string value, IEnumerable<FontEntry> all) =>
        value.Trim().Length == 0 || all.Any(f => string.Equals(f.Value, value.Trim(), StringComparison.OrdinalIgnoreCase));
}
