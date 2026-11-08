using System.Buffers.Binary;
using System.Text;
using PostFree.Core.Ssh;

namespace PostFree.Core.Tests;

/// <summary>Encrypted private keys: which files ask for a passphrase, and key paths as ssh config writes them on Windows.</summary>
public sealed class SshKeyTests
{
    /// <summary>An OpenSSH private key file whose body starts as a real one does: magic, then the cipher name.</summary>
    static string OpenSsh(string cipher)
    {
        var body = new byte[64];
        "openssh-key-v1\0"u8.CopyTo(body);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(15), cipher.Length);
        Encoding.ASCII.GetBytes(cipher).CopyTo(body, 19);
        return $"-----BEGIN OPENSSH PRIVATE KEY-----\n{Convert.ToBase64String(body).Insert(20, "\n")}\n-----END OPENSSH PRIVATE KEY-----\n";
    }

    [Fact]
    public void Tells_encrypted_keys_from_plain_ones()
    {
        Assert.False(SshConnections.IsEncryptedKey(OpenSsh("none")));
        Assert.True(SshConnections.IsEncryptedKey(OpenSsh("aes256-ctr")));
        Assert.True(SshConnections.IsEncryptedKey(OpenSsh("aes256-gcm@openssh.com")));
        Assert.True(SshConnections.IsEncryptedKey("-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,00\n\nAAAA\n-----END RSA PRIVATE KEY-----"));
        Assert.True(SshConnections.IsEncryptedKey("-----BEGIN ENCRYPTED PRIVATE KEY-----\nAAAA\n-----END ENCRYPTED PRIVATE KEY-----"));
        Assert.False(SshConnections.IsEncryptedKey("-----BEGIN RSA PRIVATE KEY-----\nAAAA\n-----END RSA PRIVATE KEY-----"));
        Assert.True(SshConnections.IsEncryptedKey("PuTTY-User-Key-File-3: ssh-ed25519\nEncryption: aes256-cbc\n"));
        Assert.False(SshConnections.IsEncryptedKey("PuTTY-User-Key-File-3: ssh-ed25519\nEncryption: none\n"));
        Assert.False(SshConnections.IsEncryptedKey("ssh-ed25519 AAAAC3Nza me@pc")); // a public key: not a locked private one
    }

    [Fact]
    public void Trusts_what_openssh_known_hosts_trusts_plain_or_hashed()
    {
        var dir = Directory.CreateTempSubdirectory("pf-known-").FullName;
        try
        {
            byte[] keyA = [0, 0, 0, 11, .. "ssh-ed25519"u8, 1, 2, 3], keyB = [0, 0, 0, 11, .. "ssh-ed25519"u8, 4, 5, 6];
            var salt = new byte[20];
            var hashed = $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(System.Security.Cryptography.HMACSHA1.HashData(salt, "[hashed.example]:2222"u8))}";
            File.WriteAllText(Path.Combine(dir, "openssh"), $"# comment\nplain.example,10.0.0.1 ssh-ed25519 {Convert.ToBase64String(keyA)}\n{hashed} ssh-ed25519 {Convert.ToBase64String(keyA)}\n@revoked * ssh-ed25519 {Convert.ToBase64String(keyB)}\n");
            var known = new KnownHosts(Path.Combine(dir, "workspace"), Path.Combine(dir, "openssh"));

            Assert.Equal(HostKeyStatus.Trusted, known.Check(HostKeyInfo.FromBlob("plain.example", 22, keyA)));
            Assert.Equal(HostKeyStatus.Trusted, known.Check(HostKeyInfo.FromBlob("10.0.0.1", 22, keyA)));
            Assert.Equal(HostKeyStatus.Trusted, known.Check(HostKeyInfo.FromBlob("hashed.example", 2222, keyA)));
            Assert.Equal(HostKeyStatus.Unknown, known.Check(HostKeyInfo.FromBlob("hashed.example", 22, keyA))); // another port is another host
            Assert.Equal(HostKeyStatus.Changed, known.Check(HostKeyInfo.FromBlob("plain.example", 22, keyB)));
            Assert.Equal(HostKeyStatus.Unknown, known.Check(HostKeyInfo.FromBlob("other.example", 22, keyA)));

            known.Trust(HostKeyInfo.FromBlob("plain.example", 22, keyB)); // accepted here: this workspace's answer wins from now on
            Assert.Equal(HostKeyStatus.Trusted, known.Check(HostKeyInfo.FromBlob("plain.example", 22, keyB)));
            Assert.Equal(4, File.ReadAllLines(Path.Combine(dir, "openssh")).Length); // OpenSSH's file is never written to
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Imported_identity_file_takes_doubled_backslashes_as_ssh_does()
    {
        var hosts = HostImport.ParseSshConfig("Host box\n    HostName 10.0.0.1\n    IdentityFile C:\\\\Users\\\\me\\\\.ssh\\\\id_ed25519\n");
        Assert.Equal(@"C:\Users\me\.ssh\id_ed25519", Assert.Single(hosts).IdentityFile);
    }
}
