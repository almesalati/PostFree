using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using LibGit2Sharp;

namespace PostFree.Core.Git;

/// <summary>
/// An object database backend that keeps written objects in memory (reads of anything else fall through to the repo's own
/// backends), so a batch of new objects can be written out as one pack instead of a loose file each. Instances made from the same
/// <see cref="Store"/> share it, so several repository handles can write into one batch.
/// </summary>
sealed class MemoryObjects(ConcurrentDictionary<ObjectId, (ObjectType Type, byte[] Data)> store) : OdbBackend
{
    public MemoryObjects() : this(new ConcurrentDictionary<ObjectId, (ObjectType, byte[])>()) { }

    public ConcurrentDictionary<ObjectId, (ObjectType Type, byte[] Data)> Store { get; } = store;

    /// <summary>
    /// Stores the files' contents as blobs, hashed in parallel, so staging finds each one present instead of writing it. A file that
    /// staging filters differently (attributes) hashes to another id and is written normally; what's never committed is never packed.
    /// </summary>
    public void AddBlobs(IEnumerable<string> files) => Parallel.ForEach(files, file =>
    {
        var data = File.ReadAllBytes(file);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {data.Length}\0")));
        sha.AppendData(data);
        Store[new ObjectId(sha.GetHashAndReset())] = (ObjectType.Blob, data);
    });

    protected override OdbBackendOperations SupportedOperations =>
        OdbBackendOperations.Read | OdbBackendOperations.ReadHeader | OdbBackendOperations.Write | OdbBackendOperations.Exists;

    public override int Read(ObjectId id, out UnmanagedMemoryStream data, out ObjectType objectType)
    {
        data = null!;
        objectType = default;
        if (!Store.TryGetValue(id, out var o)) return (int)ReturnCode.GIT_ENOTFOUND;
        data = AllocateAndBuildFrom(o.Data);
        objectType = o.Type;
        return (int)ReturnCode.GIT_OK;
    }

    public override int ReadHeader(ObjectId id, out int length, out ObjectType objectType)
    {
        length = 0;
        objectType = default;
        if (!Store.TryGetValue(id, out var o)) return (int)ReturnCode.GIT_ENOTFOUND;
        (length, objectType) = (o.Data.Length, o.Type);
        return (int)ReturnCode.GIT_OK;
    }

    public override int Write(ObjectId id, Stream dataStream, long length, ObjectType objectType)
    {
        var data = new byte[length];
        dataStream.ReadExactly(data);
        Store[id] = (objectType, data);
        return (int)ReturnCode.GIT_OK;
    }

    public override bool Exists(ObjectId id) => Store.ContainsKey(id);

    public override int ReadPrefix(string shortSha, out ObjectId id, out UnmanagedMemoryStream data, out ObjectType objectType) => throw new NotSupportedException();
    public override int ReadStream(ObjectId id, out OdbBackendStream stream) => throw new NotSupportedException();
    public override int WriteStream(long length, ObjectType objectType, out OdbBackendStream stream) => throw new NotSupportedException();
    public override int ExistsPrefix(string shortSha, out ObjectId found) => throw new NotSupportedException();
    public override int ForEach(ForEachCallback callback) => throw new NotSupportedException();
}
