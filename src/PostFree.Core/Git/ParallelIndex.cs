using System.Buffers.Binary;
using System.Security.Cryptography;
using LibGit2Sharp;

namespace PostFree.Core.Git;

/// <summary>
/// Runs a per-file index operation (staging, writing out files) over many paths on several repository handles at once, each into
/// its own index file, then merges those into the repository's index. On one handle libgit2 spends ~1.5-2 ms per file on Windows
/// (opening it under real-time antivirus, attributes, hashing); 16 handles take 2,000 files in a fraction of that.
/// </summary>
static class ParallelIndex
{
    const uint Signature = 0x44495243; // "DIRC"

    /// <summary>
    /// Splits <paramref name="paths"/> (workdir-relative, '/') over up to 16 handles; each runs <paramref name="work"/> on its share.
    /// With <paramref name="objects"/>, new objects go to that shared memory store instead of loose files. With
    /// <paramref name="keep"/>, the repository's current index entries stay too (those whose path it accepts), else they're replaced.
    /// </summary>
    public static void Run(string root, IReadOnlyList<string> paths, MemoryObjects? objects, Action<Repository, IEnumerable<string>> work,
        Func<string, bool>? keep = null)
    {
        var gitDir = Path.Combine(root, ".git");
        var n = Math.Clamp(paths.Count / 16, 1, Math.Min(Environment.ProcessorCount, 16));
        var parts = Enumerable.Range(0, n).Select(k => Path.Combine(gitDir, $"index.part{k}")).ToArray();
        try
        {
            Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = n }, k =>
            {
                using var repo = new Repository(root, new RepositoryOptions { IndexPath = parts[k] });
                if (objects is not null) repo.ObjectDatabase.AddBackend(new MemoryObjects(objects.Store), priority: 10);
                work(repo, paths.Where((_, i) => i % n == k));
                repo.Index.Write();
            });
            var index = Path.Combine(gitDir, "index");
            var current = keep is not null && File.Exists(index) ? File.ReadAllBytes(index) : null;
            var merged = Merge(parts.Where(File.Exists).Select(File.ReadAllBytes), current, keep);
            File.WriteAllBytes(index + ".tmp", merged);
            File.Move(index + ".tmp", index, overwrite: true);
        }
        finally
        {
            foreach (var part in parts) File.Delete(part);
        }
    }

    /// <summary>
    /// Index files (version 2 or 3, as libgit2 writes them) with disjoint paths → one index: the entries copied byte for byte, sorted
    /// by path, under a new header and checksum, plus the entries of <paramref name="baseIndex"/> that <paramref name="keep"/> accepts.
    /// Extensions (the tree cache) are dropped; the next commit rebuilds them.
    /// </summary>
    internal static byte[] Merge(IEnumerable<byte[]> indexes, byte[]? baseIndex = null, Func<string, bool>? keep = null)
    {
        List<(byte[] Index, int Start, int Length, int PathStart, int PathLength)> entries = [];
        var version = 2u;
        foreach (var index in baseIndex is null ? indexes : indexes.Prepend(baseIndex))
        {
            var filter = ReferenceEquals(index, baseIndex) ? keep : null;
            if (index.Length < 32 || BinaryPrimitives.ReadUInt32BigEndian(index) != Signature) throw new InvalidDataException("Not a git index.");
            var v = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(4));
            if (v is not (2 or 3)) throw new InvalidDataException($"Unsupported git index version {v}.");
            version = Math.Max(version, v);
            var count = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(8));
            var offset = 12;
            for (var i = 0; i < count; i++)
            {
                var flags = BinaryPrimitives.ReadUInt16BigEndian(index.AsSpan(offset + 60));
                var pathStart = offset + 62 + ((flags & 0x4000) != 0 ? 2 : 0); // extended flags (version 3)
                var pathLength = index.AsSpan(pathStart).IndexOf((byte)0);
                var length = (pathStart - offset + pathLength + 8) & ~7; // 1-8 NULs pad to a multiple of 8
                if (filter is null || filter(System.Text.Encoding.UTF8.GetString(index, pathStart, pathLength)))
                    entries.Add((index, offset, length, pathStart, pathLength));
                offset += length;
            }
        }
        entries.Sort((a, b) => a.Index.AsSpan(a.PathStart, a.PathLength).SequenceCompareTo(b.Index.AsSpan(b.PathStart, b.PathLength)));
        var merged = new byte[12 + entries.Sum(e => e.Length) + 20];
        BinaryPrimitives.WriteUInt32BigEndian(merged, Signature);
        BinaryPrimitives.WriteUInt32BigEndian(merged.AsSpan(4), version);
        BinaryPrimitives.WriteUInt32BigEndian(merged.AsSpan(8), (uint)entries.Count);
        var at = 12;
        foreach (var e in entries)
        {
            e.Index.AsSpan(e.Start, e.Length).CopyTo(merged.AsSpan(at));
            at += e.Length;
        }
        SHA1.HashData(merged.AsSpan(0, at), merged.AsSpan(at));
        return merged;
    }
}
