using System.Security.Cryptography;
using System.Text.Json;
using PostFree.Core.Erd;
using PostFree.Core.Sql;

namespace PostFree.Core.Storage;

/// <summary>
/// Diagram files under databases/: <c>[&lt;group&gt;/]&lt;name&gt;.erd.json</c>, beside the connection they draw (layout in Erd/ErdModel.cs).
/// Same rules as the other database files: LF, atomic writes, unchanged bytes skipped, <see cref="Mutated"/> raised for realtime.
/// </summary>
public sealed partial class WorkspaceStore
{
    public const string DiagramExt = ".erd.json";

    void LoadDiagrams(DbGroup group, DatabaseTree tree, HashSet<Guid> ids)
    {
        foreach (var file in Directory.EnumerateFiles(group.Path, "*" + DiagramExt).Order(StringComparer.Ordinal))
        {
            try
            {
                var bytes = File.ReadAllBytes(file);
                ReadOnlySpan<byte> json = bytes;
                if (json.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) json = json[3..];
                var diagram = JsonSerializer.Deserialize<ErdDiagram>(json, Json) ?? throw new InvalidDataException($"Empty file: {file}");
                if (!ids.Add(diagram.Id)) { tree.Notices.Add($"{Rel(file)}: duplicate id {diagram.Id}, skipped."); continue; }
                (diagram.Name, diagram.Path, diagram.Group, diagram.Hash) = (System.IO.Path.GetFileName(file)[..^DiagramExt.Length], file, group, HashOf(bytes));
                group.Diagrams.Add(diagram);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                tree.Notices.Add($"{Rel(file)}: {ex.Message}");
            }
        }
        group.Diagrams.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    static string HashOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes), 0, 16);

    /// <summary>The bytes of a diagram file (its lists sorted into their on-disk order first).</summary>
    public static byte[] DiagramBytes(ErdDiagram diagram)
    {
        diagram.Normalize();
        return [.. JsonSerializer.SerializeToUtf8Bytes(diagram, Json), (byte)'\n'];
    }

    /// <summary>Writes the diagram into <paramref name="dir"/>; a rename or move moves the file. Sets its <see cref="ErdDiagram.Hash"/>.</summary>
    public void Save(ErdDiagram diagram, string dir)
    {
        diagram.Path = Place(diagram.Path, dir, diagram.Name, DiagramExt);
        var bytes = DiagramBytes(diagram);
        diagram.Hash = HashOf(bytes);
        if (WriteAtomic(diagram.Path, bytes)) Mutated?.Invoke(StoreMutation.Written, diagram.Path, null);
    }
}
