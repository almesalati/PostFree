using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace PostFree.Core.Ssh;

/// <summary>
/// The user's SSH agent (the agent protocol, draft-ietf-sshm-ssh-agent): lists its keys and has it sign with them; the private keys
/// never leave it. <c>SSH_AUTH_SOCK</c> on Linux and macOS; on Windows the OpenSSH agent service and Pageant, over named pipes.
/// </summary>
/// <param name="open">Connects to the agent: once per question, as the agent may close between two.</param>
// NOTE: keys only: certificates in the agent are left out, and an RSA key signs with SHA-2 (servers before OpenSSH 7.2 want SHA-1).
sealed class SshAgent(Func<CancellationToken, Task<Stream>> open)
{
    const byte RequestIdentities = 11, Identities = 12, SignRequest = 13, SignResponse = 14;
    const int MaxMessage = 1024 * 1024;

    /// <summary>Listing is instant for a live agent; a signature may wait for the user (a confirmation, a touch on a hardware key).</summary>
    static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(3), SignTimeout = TimeSpan.FromMinutes(1);

    /// <summary>The agents that run now. Reading what isn't there costs nothing: a missing pipe or socket is never waited for.</summary>
    public static IReadOnlyList<SshAgent> Running()
    {
        var socket = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        if (!OperatingSystem.IsWindows())
            return string.IsNullOrEmpty(socket) || !File.Exists(socket) ? [] : [new(async ct =>
            {
                var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try { await s.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct).ConfigureAwait(false); }
                catch
                {
                    s.Dispose();
                    throw;
                }
                return new NetworkStream(s, ownsSocket: true);
            })];

        const string Pipes = @"\\.\pipe\", OpenSsh = "openssh-ssh-agent";
        var pageant = $"pageant.{Environment.UserName}.";
        try
        {
            // The OpenSSH agent is a system service; Pageant runs as the user, so a pipe of its name owned by someone else is refused.
            return [.. Directory.EnumerateFiles(Pipes).Select(p => p[Pipes.Length..])
                .Where(p => p.Equals(OpenSsh, StringComparison.OrdinalIgnoreCase) || p.StartsWith(pageant, StringComparison.OrdinalIgnoreCase))
                .Select(p => new SshAgent(async ct =>
                {
                    var own = !p.Equals(OpenSsh, StringComparison.OrdinalIgnoreCase);
                    var pipe = new NamedPipeClientStream(".", p, PipeDirection.InOut, PipeOptions.Asynchronous | (own ? PipeOptions.CurrentUserOnly : 0));
                    try { await pipe.ConnectAsync(ct).ConfigureAwait(false); }
                    catch
                    {
                        await pipe.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                    return pipe;
                }))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The keys of every agent in <paramref name="agents"/>; one that doesn't answer counts as empty.</summary>
    public static async Task<IReadOnlyList<SshAgentKey>> KeysAsync(IReadOnlyList<SshAgent> agents, CancellationToken ct)
    {
        List<SshAgentKey> keys = [];
        foreach (var agent in agents)
            try { keys.AddRange(await agent.ListAsync(ct).ConfigureAwait(false)); }
            catch (Exception ex) when (IsAgentError(ex) && !ct.IsCancellationRequested) { }
        return keys;
    }

    static bool IsAgentError(Exception ex) => ex is IOException or SocketException or UnauthorizedAccessException or OperationCanceledException or InvalidDataException;

    public async Task<IReadOnlyList<SshAgentKey>> ListAsync(CancellationToken ct = default)
    {
        var reply = await AskAsync([RequestIdentities], ListTimeout, ct).ConfigureAwait(false);
        if (reply is not [Identities, _, _, _, _, ..]) return []; // it failed or is locked
        var count = BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(1));
        var at = 5;
        List<SshAgentKey> keys = [];
        for (var i = 0; i < count; i++)
        {
            var blob = Text(reply, ref at);
            _ = Text(reply, ref at); // the comment
            var inner = 0;
            var type = Encoding.ASCII.GetString(Text(blob, ref inner));
            if (!type.Contains("-cert-", StringComparison.Ordinal)) keys.Add(new(this, type, blob));
        }
        return keys;
    }

    /// <summary>The signature as SSH sends it (algorithm name and value). Blocks: SSH.NET signs synchronously, on its connect thread.</summary>
    /// <exception cref="SshException">The agent refused, or stopped answering.</exception>
    internal byte[] Sign(byte[] key, byte[] data, uint flags)
    {
        var message = new byte[1 + 4 + key.Length + 4 + data.Length + 4];
        message[0] = SignRequest;
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(1), key.Length);
        key.CopyTo(message, 5);
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(5 + key.Length), data.Length);
        data.CopyTo(message, 9 + key.Length);
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(9 + key.Length + data.Length), flags);
        try
        {
            var reply = AskAsync(message, SignTimeout, CancellationToken.None).GetAwaiter().GetResult();
            var at = 1;
            return reply is [SignResponse, ..] ? Text(reply, ref at) : throw new SshException("The SSH agent refused to sign with its key.");
        }
        catch (Exception ex) when (IsAgentError(ex)) { throw new SshException($"The SSH agent didn't sign: {ex.Message}", ex); }
    }

    async Task<byte[]> AskAsync(byte[] message, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var stream = await open(limit.Token).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var frame = new byte[4 + message.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame, message.Length);
            message.CopyTo(frame, 4);
            await stream.WriteAsync(frame, limit.Token).ConfigureAwait(false);
            await stream.FlushAsync(limit.Token).ConfigureAwait(false);
            var head = new byte[4];
            await stream.ReadExactlyAsync(head, limit.Token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32BigEndian(head);
            if (length is <= 0 or > MaxMessage) throw new InvalidDataException("The SSH agent sent a malformed answer.");
            var reply = new byte[length];
            await stream.ReadExactlyAsync(reply, limit.Token).ConfigureAwait(false);
            return reply;
        }
    }

    /// <summary>An SSH string: its length, then its bytes.</summary>
    static byte[] Text(byte[] from, ref int at)
    {
        if (from.Length - at < 4) throw new InvalidDataException("The SSH agent sent a malformed answer.");
        var length = BinaryPrimitives.ReadInt32BigEndian(from.AsSpan(at));
        at += 4;
        if (length < 0 || length > from.Length - at) throw new InvalidDataException("The SSH agent sent a malformed answer.");
        at += length;
        return from[(at - length)..at];
    }
}

/// <summary>A key the agent holds, for SSH.NET's public key sign-in.</summary>
sealed class SshAgentKey : IPrivateKeySource
{
    readonly byte[] _blob;

    public SshAgentKey(SshAgent agent, string type, byte[] blob)
    {
        _blob = blob;
        HostKeyAlgorithms = type == "ssh-rsa"
            ? [new Algorithm(agent, "rsa-sha2-512", blob, 4), new Algorithm(agent, "rsa-sha2-256", blob, 2)]
            : [new Algorithm(agent, type, blob, 0)];
    }

    public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; }

    /// <summary>Is this the key of the private key file <paramref name="path"/>? Told by the public key beside it (<c>.pub</c>).</summary>
    public bool IsKeyOf(string path)
    {
        try { return File.ReadAllText(path + ".pub").Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries) is [_, var key, ..] && key == Convert.ToBase64String(_blob); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    sealed class Algorithm(SshAgent agent, string name, byte[] blob, uint flags) : HostAlgorithm(name)
    {
        public override byte[] Data => blob;
        public override byte[] Sign(byte[] data) => agent.Sign(blob, data, flags);
        public override bool VerifySignature(byte[] data, byte[] signature) => throw new NotSupportedException(); // servers' keys are never these
    }
}
