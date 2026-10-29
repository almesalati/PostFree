using System.Globalization;
using System.Text;
using PostFree.Core.Storage;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.EventEmitters;
using YamlDotNet.Serialization.NamingConventions;

namespace PostFree.Core.Infra;

/// <summary>What <see cref="InfraStore.Load"/> read; <see cref="Notices"/>: files that could not be read (skipped, not fatal).</summary>
public sealed record InfraLoadResult(InfraInventory Inventory, IReadOnlyList<string> Notices);

/// <summary>
/// The inventory on disk: <c>infrastructure/{hardware,systems,services,networks}/&lt;slug&gt;.yaml</c>, one item per file, written
/// with the workspace's atomic write (temp + rename, unchanged bytes skipped), LF line endings and a fixed key order, so git diffs
/// stay clean. The file name follows the item's name (a rename moves the file); identity is the id inside. Not thread-safe: callers
/// serialize writes (the app runs them one at a time on the pool).
/// </summary>
public sealed class InfraStore(string root)
{
    public const string DirName = "infrastructure", Ext = ".yaml";

    public string Root { get; } = System.IO.Path.GetFullPath(root);
    public string InfraDir => System.IO.Path.Combine(Root, DirName);
    public string DirOf(InfraCategory category) => System.IO.Path.Combine(InfraDir, InfraNames.Dir(category));

    static readonly InfraCategory[] Categories = Enum.GetValues<InfraCategory>();

    static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .WithEnumNamingConvention(HyphenatedNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull | DefaultValuesHandling.OmitEmptyCollections)
        .WithIndentedSequences()
        .WithQuotingNecessaryStrings() // "null", "yes", "24" stay strings when read back
        .WithNewLine("\n")
        .WithEventEmitter(next => new LiteralMultiline(next))
        .Build();

    static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .WithEnumNamingConvention(HyphenatedNamingConvention.Instance)
        .IgnoreUnmatchedProperties() // keys from a newer version survive a read (but not a rewrite)
        .Build();

    /// <summary>Reads every item. A file that can't be parsed (or repeats an id) becomes a notice and is skipped.</summary>
    // NOTE: sequential reads; an inventory is hundreds of small files. Parallelize like WorkspaceStore.Load if that grows.
    public InfraLoadResult Load()
    {
        var inventory = new InfraInventory();
        List<string> notices = [];
        HashSet<Guid> ids = [];
        foreach (var category in Categories)
        {
            var dir = DirOf(category);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*" + Ext).Order(StringComparer.Ordinal))
            {
                var rel = System.IO.Path.GetRelativePath(Root, file).Replace('\\', '/');
                try
                {
                    var item = Deserialize(category, ReadText(file));
                    if (!ids.Add(item.Id)) { notices.Add($"{rel}: duplicate id {item.Id}, skipped."); continue; }
                    item.Path = file;
                    inventory.Items.Add(item);
                }
                catch (Exception ex) when (ex is YamlException or IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    notices.Add($"{rel}: {FirstLine(ex.Message)}");
                }
            }
        }
        return new(inventory, notices);
    }

    /// <summary>
    /// Writes the item to its file. A new item (empty <see cref="InfraItem.Path"/>) gets <c>&lt;slug&gt;.yaml</c>, de-duplicated
    /// with -2, -3; a renamed one moves to its new slug. Returns the old full path when the file moved, else null.
    /// </summary>
    public string? Save(InfraItem item)
    {
        if (item.Notes is { } notes) item.Notes = notes.ReplaceLineEndings("\n"); // a literal block can't hold \r
        var dir = DirOf(item.Category);
        Directory.CreateDirectory(dir);
        var slug = Slugify(item.Name);
        var keep = item.Path.Length > 0 && SameDir(item.Path, dir) && SlugMatches(System.IO.Path.GetFileNameWithoutExtension(item.Path), slug);
        var target = keep ? item.Path : UniquePath(dir, slug, except: item.Path);
        string? old = null;
        if (item.Path.Length > 0 && !SamePath(item.Path, target) && File.Exists(item.Path))
        {
            File.Move(item.Path, target);
            old = item.Path;
        }
        item.Path = target;
        WorkspaceStore.WriteAtomic(target, Encoding.UTF8.GetBytes(Serialize(item)));
        return old;
    }

    public static void Delete(InfraItem item)
    {
        if (item.Path.Length > 0 && File.Exists(item.Path)) File.Delete(item.Path);
    }

    /// <summary>The file content of an item: fixed key order, LF, trailing newline.</summary>
    public static string Serialize(InfraItem item) => Serializer.Serialize(item, item.GetType()).ReplaceLineEndings("\n");

    /// <summary>Serializes any value with the inventory's YAML settings (used by the whole-inventory export).</summary>
    public static string SerializeValue(object value) => Serializer.Serialize(value).ReplaceLineEndings("\n");

    public static T DeserializeValue<T>(string yaml) => Deserializer.Deserialize<T>(yaml);

    public static InfraItem Deserialize(InfraCategory category, string yaml) => (category switch
    {
        InfraCategory.Hardware => Deserializer.Deserialize<HardwareItem>(yaml),
        InfraCategory.System => Deserializer.Deserialize<SystemItem>(yaml),
        InfraCategory.Service => Deserializer.Deserialize<ServiceItem>(yaml),
        _ => (InfraItem?)Deserializer.Deserialize<NetworkItem>(yaml),
    }) ?? throw new InvalidDataException("Empty file.");

    /// <summary>A deep copy (same id and path): the editor's working copy and drafts.</summary>
    public static T Clone<T>(T item) where T : InfraItem
    {
        var copy = (T)Deserialize(item.Category, Serialize(item));
        copy.Path = item.Path;
        return copy;
    }

    /// <summary>"Core Switch #1" → "core-switch-1": lower-case ASCII letters and digits, accents folded, other runs become one dash.</summary>
    public static string Slugify(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            var lower = char.ToLowerInvariant(c);
            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(lower);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > 60) slug = slug[..60].TrimEnd('-');
        return slug.Length == 0 ? "item" : slug;
    }

    /// <summary>"server" and "server-2" both match the slug "server": a de-duplicated file keeps its name.</summary>
    static bool SlugMatches(string fileSlug, string slug) =>
        fileSlug == slug || fileSlug.StartsWith(slug + "-", StringComparison.Ordinal) && int.TryParse(fileSlug.AsSpan(slug.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 2;

    static string UniquePath(string dir, string slug, string? except)
    {
        var path = System.IO.Path.Combine(dir, slug + Ext);
        for (var n = 2; File.Exists(path) && !SamePath(path, except); n++)
            path = System.IO.Path.Combine(dir, $"{slug}-{n}{Ext}");
        return path;
    }

    static bool SamePath(string a, string? b) =>
        b is { Length: > 0 } && string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    static bool SameDir(string file, string dir) => SamePath(System.IO.Path.GetDirectoryName(file)!, dir);

    static string ReadText(string path)
    {
        var text = File.ReadAllText(path); // strips a UTF-8 BOM
        return text.Length == 0 ? throw new InvalidDataException("Empty file.") : text;
    }

    static string FirstLine(string s) => s.AsSpan().IndexOfAny('\r', '\n') is var i and >= 0 ? s[..i] : s;

    /// <summary>Multi-line strings (notes) as literal blocks: one line in the file per line of text, readable diffs.</summary>
    sealed class LiteralMultiline(IEventEmitter next) : ChainedEventEmitter(next)
    {
        public override void Emit(ScalarEventInfo eventInfo, IEmitter emitter)
        {
            if (eventInfo.Source.Value is string s && s.Contains('\n')) eventInfo.Style = ScalarStyle.Literal;
            base.Emit(eventInfo, emitter);
        }
    }
}
