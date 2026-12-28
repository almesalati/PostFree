using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using PostFree.Core.Ssh;
using PostFree.Core.Vnc;

namespace PostFree.Core.Tests;

/// <summary>Sign-in with the keys of an SSH agent, against an agent that speaks the protocol in memory; and connections that notice a dead peer.</summary>
public sealed class SshAgentTests
{
    static byte[] Text(ReadOnlySpan<byte> value)
    {
        var bytes = new byte[4 + value.Length];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value.Length);
        value.CopyTo(bytes.AsSpan(4));
        return bytes;
    }

    static byte[] Text(string value) => Text(Encoding.ASCII.GetBytes(value));

    static byte[] RsaBlob(RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        return [.. Text("ssh-rsa"), .. Text(p.Exponent!), .. Text([0, .. p.Modulus!])];
    }

    /// <summary>An agent holding <paramref name="rsa"/> (null: it answers every request with <paramref name="answer"/>).</summary>
    static SshAgent Agent(RSA? rsa, byte[]? answer = null) => new(ct =>
    {
        Pipe toAgent = new(), toClient = new();
        _ = Task.Run(async () =>
        {
            var (input, output) = (toAgent.Reader.AsStream(), toClient.Writer.AsStream());
            var head = new byte[4];
            await input.ReadExactlyAsync(head);
            var message = new byte[BinaryPrimitives.ReadInt32BigEndian(head)];
            await input.ReadExactlyAsync(message);
            await output.WriteAsync(Text(answer ?? Reply(message, rsa!)));
            await output.FlushAsync();
        });
        return Task.FromResult<Stream>(new Duplex(toClient.Reader.AsStream(), toAgent.Writer.AsStream()));
    });

    static byte[] Reply(byte[] message, RSA rsa)
    {
        var blob = RsaBlob(rsa);
        if (message[0] == 11) // a certificate too: it is left out
            return [12, 0, 0, 0, 2, .. Text(blob), .. Text("me@pc"), .. Text(Text("ssh-rsa-cert-v01@openssh.com")), .. Text("cert")];
        var length = BinaryPrimitives.ReadInt32BigEndian(message.AsSpan(5 + blob.Length));
        var data = message.AsSpan(9 + blob.Length, length).ToArray();
        var (name, hash) = BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(9 + blob.Length + length)) switch
        {
            4 => ("rsa-sha2-512", HashAlgorithmName.SHA512),
            2 => ("rsa-sha2-256", HashAlgorithmName.SHA256),
            _ => ("ssh-rsa", HashAlgorithmName.SHA1),
        };
        return [14, .. Text([.. Text(name), .. Text(rsa.SignData(data, hash, RSASignaturePadding.Pkcs1))])];
    }

    sealed class Duplex(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => read.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => write.WriteAsync(buffer, ct);
        public override Task FlushAsync(CancellationToken ct) => write.FlushAsync(ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Lists_the_agents_keys_and_signs_with_them()
    {
        using var rsa = RSA.Create(2048);
        var key = Assert.Single(await Agent(rsa).ListAsync(Ct));
        Assert.Equal(["rsa-sha2-512", "rsa-sha2-256"], key.HostKeyAlgorithms.Select(a => a.Name));
        var data = "to be signed"u8.ToArray();
        var signed = key.HostKeyAlgorithms.First().Sign(data);
        byte[] name = Text("rsa-sha2-512");
        Assert.Equal(name, signed[..name.Length]);
        Assert.True(rsa.VerifyData(data, signed[(name.Length + 4)..], HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1));

        var dir = Directory.CreateTempSubdirectory("pf-agent-").FullName;
        try
        {
            var file = Path.Combine(dir, "id_rsa");
            Assert.False(key.IsKeyOf(file)); // no public key beside it
            File.WriteAllText(file + ".pub", $"ssh-rsa {Convert.ToBase64String(RsaBlob(rsa))} me@pc\n");
            Assert.True(key.IsKeyOf(file));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task An_agent_that_fails_or_answers_nonsense_has_no_keys()
    {
        SshAgent[] broken = [Agent(null, [5]), Agent(null, [12, 0, 0, 0, 9, 0, 0, 1]), Agent(null, [12, 127, 255, 255, 255]), new(_ => throw new IOException("gone"))];
        foreach (var agent in broken) Assert.Empty(await SshAgent.KeysAsync([agent], Ct));
        using var rsa = RSA.Create(2048);
        Assert.Single(await SshAgent.KeysAsync([.. broken, Agent(rsa)], Ct)); // the others still count
    }

    /// <summary>Against a real server: an OpenSSH container that only takes the agent's key.</summary>
    [Fact(Explicit = true)]
    public async Task Live_sign_in_with_an_agent_key()
    {
        var (host, port) = (Environment.GetEnvironmentVariable("PF_AGENT_HOST")!.Split(':')[0], int.Parse(Environment.GetEnvironmentVariable("PF_AGENT_HOST")!.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("PF_AGENT_KEY")!, Ct));
        var dir = Directory.CreateTempSubdirectory("pf-agent-").FullName;
        try
        {
            using var pool = new SshConnections(KnownHosts.ForWorkspace(dir)) { ConfirmHostKey = _ => Task.FromResult(true), Agents = () => [Agent(rsa)] };
            var target = new SshTarget(Guid.NewGuid(), "live", host, port, Environment.GetEnvironmentVariable("PF_SSH_USER") ?? "test", SshAuthKind.DefaultKeys, null, null, null, null);
            Assert.Equal("ok", (await pool.RunAsync(target, "echo ok", Ct)).Output.Trim());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Vnc_connections_probe_a_silent_peer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var stream = Assert.IsType<NetworkStream>(await VncTarget.Tcp("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port).OpenAsync(Ct));
        Assert.NotEqual(0, (int)stream.Socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        Assert.Equal(15, (int)stream.Socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
    }
}
