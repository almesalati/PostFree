using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PostFree.Core.Ssh;

/// <summary>A host key that isn't trusted yet (Unknown) or differs from the trusted one (Changed): the question the UI asks.</summary>
public sealed record HostKeyQuestion(string HostName, HostKeyInfo Key, HostKeyStatus Status);

/// <summary>A keyboard-interactive prompt the stored password doesn't answer (a one-time code, a second factor).</summary>
public sealed record SshPrompt(string HostName, string Instruction, string Request, bool Echo);

/// <summary>An encrypted private key with no passphrase stored, or a wrong one (<see cref="Retry"/>): the question the UI asks.</summary>
public sealed record SshPassphraseQuestion(Guid HostId, string HostName, string KeyPath, bool Retry);

/// <summary>The answer to a <see cref="SshPassphraseQuestion"/>; <see cref="Unlocked"/> runs (any thread) once it opens the key, to store it, say.</summary>
public sealed record SshPassphraseAnswer(string Passphrase, Action? Unlocked = null);

/// <summary>The connection was refused because its host key isn't trusted (the user said no, or nobody could be asked).</summary>
public sealed class SshHostKeyException(string hostName, HostKeyInfo key, HostKeyStatus status, Exception? inner = null)
    : Exception(status == HostKeyStatus.Changed
        ? $"The host key of {hostName} has changed ({key.KeyType} {key.Fingerprint}). Connection refused."
        : $"The host key of {hostName} ({key.KeyType} {key.Fingerprint}) is not trusted.", inner)
{
    public HostKeyInfo Key { get; } = key;
    public HostKeyStatus Status { get; } = status;
}

/// <summary>
/// The SSH connections of a workspace, shared by every feature (shell, files, tunnels, commands): one pooled <see cref="SshClient"/>
/// per host, opened on first use, kept while leased and for <see cref="IdleTimeout"/> after, reopened when it dropped or its
/// <see cref="SshTarget"/> changed. Jump hosts are pooled hosts too; a connection through one rides a local forward over the hop's
/// connection (direct-tcpip). Host keys are checked against <see cref="KnownHosts"/>; an unknown or changed key goes to
/// <see cref="ConfirmHostKey"/> and is trusted only on yes. All work runs on the pool; every method may be called from the UI thread.
/// </summary>
public sealed class SshConnections(KnownHosts knownHosts) : IDisposable
{
    sealed class Pooled(SshTarget target)
    {
        public readonly SshTarget Target = target;
        public Task<Chain<SshClient>> Open = null!;
        public int Refs, Idle;
        public bool Dropped, Closed;
    }

    /// <summary>A connected client and what carries it: the forward on the hop's connection, and the hop's lease.</summary>
    sealed record Chain<T>(T Client, ForwardedPortLocal? Via, SshLease? Hop) where T : BaseClient
    {
        public void Close()
        {
            try { Client.Dispose(); }
            catch (Exception ex) when (IsConnectError(ex)) { }
            CloseCarrier(Via, Hop);
        }
    }

    static void CloseCarrier(ForwardedPortLocal? via, SshLease? hop)
    {
        if (via is not null)
        {
            try
            {
                hop?.Client.RemoveForwardedPort(via);
                via.Dispose();
            }
            catch (Exception ex) when (IsConnectError(ex)) { }
        }
        hop?.Dispose();
    }

    readonly Lock _gate = new();
    readonly Dictionary<Guid, Pooled> _pool = [];
    bool _disposed;

    public KnownHosts KnownHosts { get; } = knownHosts;

    /// <summary>Asked (any thread) when a host key is unknown or changed; true trusts it and the connection goes on. Null: refused.</summary>
    public Func<HostKeyQuestion, Task<bool>>? ConfirmHostKey { get; set; }

    /// <summary>Asked (on a pool thread, which waits for the answer) for keyboard-interactive prompts; null or a null answer sends nothing.</summary>
    public Func<SshPrompt, Task<string?>>? Prompt { get; set; }

    /// <summary>
    /// Asked (any thread) for the passphrase of an encrypted key when none is stored or the stored one is wrong; null cancels. An
    /// answer that opens the key is kept in memory for the session (by key file), as ssh-agent would; storing it is up to the asker.
    /// </summary>
    public Func<SshPassphraseQuestion, Task<SshPassphraseAnswer?>>? AskPassphrase { get; set; }

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _passphrases = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> _passwords = new();

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>How long a pooled connection stays open with no lease.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A pooled connection opened or closed (any thread).</summary>
    public event Action? Changed;

    /// <summary>Hosts with an open pooled connection now.</summary>
    public IReadOnlyCollection<Guid> Connected
    {
        get
        {
            lock (_gate)
                return [.. _pool.Values.Where(p => !p.Dropped && p.Open.IsCompletedSuccessfully && Alive(p.Open.Result.Client)).Select(p => p.Target.Id)];
        }
    }

    // ---- Connections ----

    /// <summary>The pooled connection of <paramref name="target"/> (opened now if needed). Dispose the lease when done with it.</summary>
    public Task<SshLease> ConnectAsync(SshTarget target, CancellationToken ct = default) => Task.Run(() => AcquireAsync(target, ct), ct);

    async Task<SshLease> AcquireAsync(SshTarget target, CancellationToken ct)
    {
        Pooled entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_pool.TryGetValue(target.Id, out entry!) || entry.Target != target || IsDead(entry))
            {
                if (entry is not null) Retire(entry);
                entry = new Pooled(target);
                entry.Open = OpenPooledAsync(entry);
                _pool[target.Id] = entry;
            }
            entry.Refs++;
        }
        try
        {
            var chain = await entry.Open.WaitAsync(ct).ConfigureAwait(false);
            return new SshLease(this, entry, chain.Client, target);
        }
        catch
        {
            Release(entry);
            throw;
        }
    }

    static bool IsDead(Pooled p) => p.Dropped || p.Open.IsFaulted || p.Open.IsCanceled || p.Open.IsCompletedSuccessfully && !Alive(p.Open.Result.Client);

    /// <summary>Connected (false once disposed: IsConnected throws then).</summary>
    internal static bool Alive(BaseClient client)
    {
        try { return client.IsConnected; }
        catch (ObjectDisposedException) { return false; }
    }

    async Task<Chain<SshClient>> OpenPooledAsync(Pooled entry)
    {
        await Task.Yield(); // out of the pool lock
        var chain = await OpenChainAsync(entry.Target, info => new SshClient(info), CancellationToken.None).ConfigureAwait(false);
        chain.Client.ErrorOccurred += (_, _) =>
        {
            lock (_gate) entry.Dropped = true;
            Changed?.Invoke();
        };
        Changed?.Invoke();
        return chain;
    }

    /// <summary>A lease ended: the last one starts the idle timer (or closes a retired connection now).</summary>
    internal void Release(object handle)
    {
        var entry = (Pooled)handle;
        int idle;
        lock (_gate)
        {
            if (--entry.Refs > 0) return;
            if (_disposed || IsDead(entry) || !_pool.TryGetValue(entry.Target.Id, out var current) || current != entry)
            {
                Retire(entry);
                return;
            }
            idle = ++entry.Idle;
        }
        _ = Task.Delay(IdleTimeout).ContinueWith(_ =>
        {
            lock (_gate)
                if (entry.Refs == 0 && entry.Idle == idle) Retire(entry);
        }, TaskScheduler.Default);
    }

    /// <summary>Out of the pool; closed once its leases are gone (under the lock).</summary>
    void Retire(Pooled entry)
    {
        if (_pool.TryGetValue(entry.Target.Id, out var current) && current == entry) _pool.Remove(entry.Target.Id);
        entry.Dropped = true;
        if (entry.Refs > 0 || entry.Closed) return;
        entry.Closed = true;
        _ = entry.Open.ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            t.Result.Close();
            Changed?.Invoke();
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Opens a client of type <typeparamref name="T"/> to <paramref name="t"/>: through its jump host's pooled connection when it has
    /// one, checking the host key, asking <see cref="ConfirmHostKey"/> (then connecting once more) when it isn't trusted.
    /// </summary>
    async Task<Chain<T>> OpenChainAsync<T>(SshTarget t, Func<ConnectionInfo, T> create, CancellationToken ct) where T : BaseClient
    {
        SshLease? hop = null;
        ForwardedPortLocal? via = null;
        try
        {
            var (host, port) = (t.Address, t.Port);
            if (t.Jump is { } jump)
            {
                hop = await AcquireAsync(jump, ct).ConfigureAwait(false);
                via = new ForwardedPortLocal("127.0.0.1", 0, t.Address, (uint)t.Port);
                hop.Client.AddForwardedPort(via);
                via.Start();
                (host, port) = ("127.0.0.1", (int)via.BoundPort);
            }
            var prompted = new StrongBox<bool>();
            var info = await InfoAsync(t, host, port, prompted, ct).ConfigureAwait(false);
            bool trustAsked = false, passwordAsked = false;
            while (true)
            {
                prompted.Value = false;
                HostKeyInfo? rejected = null;
                var status = HostKeyStatus.Trusted;
                var client = create(info);
                client.KeepAliveInterval = KeepAlive;
                client.HostKeyReceived += (_, e) =>
                {
                    var key = HostKeyInfo.FromBlob(t.Address, t.Port, e.HostKey);
                    status = KnownHosts.Check(key);
                    e.CanTrust = status == HostKeyStatus.Trusted;
                    if (!e.CanTrust) rejected = key;
                };
                try
                {
                    await client.ConnectAsync(ct).ConfigureAwait(false);
                    return new Chain<T>(client, via, hop);
                }
                catch (Exception ex) when (rejected is not null && IsConnectError(ex))
                {
                    client.Dispose();
                    var question = new HostKeyQuestion(t.Name, rejected, status);
                    if (trustAsked || ConfirmHostKey is not { } confirm || !await confirm(question).ConfigureAwait(false))
                        throw new SshHostKeyException(t.Name, rejected, status, ex);
                    trustAsked = true;
                    KnownHosts.Trust(rejected);
                }
                catch (SshAuthenticationException) when (t.Auth == SshAuthKind.Password && string.IsNullOrEmpty(t.Password) && !_passwords.ContainsKey(t.Id)
                    && !passwordAsked && !prompted.Value && Prompt is not null)
                {
                    // No password stored and the server didn't ask one through keyboard-interactive: ask now, as ssh does once it
                    // knows the server wants one, and sign in again. Kept for the session; forgotten when the server refuses it.
                    client.Dispose();
                    passwordAsked = true;
                    if (await Prompt(new SshPrompt(t.Name, "", $"Password for {t.User}@{t.Address}:", Echo: false)).WaitAsync(ct).ConfigureAwait(false) is not { Length: > 0 } typed) throw;
                    _passwords[t.Id] = typed;
                    info = await InfoAsync(t, host, port, prompted, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    client.Dispose();
                    if (ex is SshAuthenticationException) _passwords.TryRemove(t.Id, out _);
                    throw;
                }
            }
        }
        catch
        {
            CloseCarrier(via, hop);
            throw;
        }
    }

    async Task<ConnectionInfo> InfoAsync(SshTarget t, string host, int port, StrongBox<bool> prompted, CancellationToken ct)
    {
        List<AuthenticationMethod> methods = [];
        switch (t.Auth)
        {
            case SshAuthKind.Password:
                // None stored: one typed this session (OpenChainAsync asks when the server refuses without it).
                var password = t.Password is { Length: > 0 } stored ? stored : _passwords.GetValueOrDefault(t.Id);
                if (password is not null) methods.Add(new PasswordAuthenticationMethod(t.User, password));
                methods.Add(Interactive(t, password, prompted));
                break;
            case SshAuthKind.KeyboardInteractive:
                methods.Add(Interactive(t, t.Password, prompted));
                break;
            case SshAuthKind.PrivateKey:
                if (t.KeyPath is null) throw new InvalidOperationException($"{t.Name}: no private key file is set.");
                methods.Add(new PrivateKeyAuthenticationMethod(t.User, await FromAgentAsync(t, t.KeyPath, ct).ConfigureAwait(false) ??
                    await OpenKeyAsync(t, t.KeyPath, ct).ConfigureAwait(false) ?? throw new SshPassPhraseNullOrEmptyException("The private key is encrypted: enter its passphrase.")));
                break;
            default:
                List<IPrivateKeySource> keys = [];
                var agent = await SshAgent.KeysAsync(Agents(), ct).ConfigureAwait(false);
                foreach (var file in DefaultKeyFiles())
                {
                    if (agent.FirstOrDefault(k => k.IsKeyOf(file)) is { } held)
                    {
                        keys.Add(held);
                        continue;
                    }
                    // A key the user didn't unlock, or can't be read, is skipped, as ssh does.
                    try { if (await OpenKeyAsync(t, file, ct).ConfigureAwait(false) is { } key) keys.Add(key); }
                    catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException) { }
                }
                // A server hangs up after a few refused keys (OpenSSH: 6 tries), before a password could be asked: the agent's others
                // only as far as they fit.
                foreach (var key in agent.Except(keys).ToList())
                    if (keys.Append(key).Sum(k => k.HostKeyAlgorithms.Count) <= MaxKeyTries) keys.Add(key);
                if (keys.Count > 0) methods.Add(new PrivateKeyAuthenticationMethod(t.User, [.. keys]));
                methods.Add(Interactive(t, t.Password, prompted));
                break;
        }
        return new ConnectionInfo(host, port, t.User, [.. methods]) { Timeout = Timeout };
    }

    const int MaxKeyTries = 5;

    /// <summary>The SSH agents to ask for keys (tests use their own).</summary>
    internal Func<IReadOnlyList<SshAgent>> Agents { get; set; } = SshAgent.Running;

    /// <summary>The agent's copy of an encrypted key file whose passphrase isn't known, so it isn't asked for; null when it has none.</summary>
    async Task<IPrivateKeySource?> FromAgentAsync(SshTarget t, string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        if (!string.IsNullOrEmpty(t.Passphrase) || _passphrases.ContainsKey(full) || !File.Exists(full + ".pub") || !File.Exists(full)
            || !IsEncryptedKey(await File.ReadAllTextAsync(full, ct).ConfigureAwait(false))) return null;
        return (await SshAgent.KeysAsync(Agents(), ct).ConfigureAwait(false)).FirstOrDefault(k => k.IsKeyOf(full));
    }

    /// <summary>~/.ssh/id_ed25519, id_ecdsa and id_rsa that exist.</summary>
    static IEnumerable<string> DefaultKeyFiles()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        return ((string[])["id_ed25519", "id_ecdsa", "id_rsa"]).Select(n => Path.Combine(dir, n)).Where(File.Exists);
    }

    /// <summary>
    /// Opens a private key: unencrypted, with the stored passphrase, with the one given earlier this session, or with one asked for
    /// (<see cref="AskPassphrase"/>, three tries). Null when the user cancels or nobody can be asked.
    /// </summary>
    /// <exception cref="IOException">The file can't be read (FileNotFoundException when it's missing).</exception>
    /// <exception cref="SshException">Not a private key SSH.NET reads (a PuTTY .ppk, a public key).</exception>
    async Task<PrivateKeyFile?> OpenKeyAsync(SshTarget t, string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        var pass = t.Passphrase is { Length: > 0 } stored ? stored : _passphrases.GetValueOrDefault(full);
        Action? unlocked = null;
        for (var tries = 0; ; tries++)
        {
            // SSH.NET reports a missing or wrong passphrase in several ways (by key format: SshException, CryptographicException,
            // a cipher's own), so any failure but a file error on a key that is encrypted means "locked".
            try
            {
                var key = string.IsNullOrEmpty(pass) ? new PrivateKeyFile(full) : new PrivateKeyFile(full, pass);
                if (!string.IsNullOrEmpty(pass)) _passphrases[full] = pass;
                unlocked?.Invoke();
                return key;
            }
            catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException) && IsEncryptedKey(File.ReadAllText(full))) { }
            catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or SshException))
            {
                throw new SshException($"{Path.GetFileName(full)}: not a private key file this app can read ({ex.Message})", ex);
            }
            if (tries == 3 || AskPassphrase is not { } ask) return null;
            if (await ask(new SshPassphraseQuestion(t.Id, t.Name, full, Retry: !string.IsNullOrEmpty(pass))).WaitAsync(ct).ConfigureAwait(false) is not { } answer) return null;
            (pass, unlocked) = (answer.Passphrase, answer.Unlocked);
        }
    }

    /// <summary>A private key file's text says it is encrypted: PEM/PKCS#8 "ENCRYPTED", PuTTY "Encryption:", or an OpenSSH key whose cipher isn't "none".</summary>
    internal static bool IsEncryptedKey(string text)
    {
        if (text.Contains("ENCRYPTED", StringComparison.Ordinal)) return true;
        if (text.Contains("Encryption: ", StringComparison.Ordinal)) return !text.Contains("Encryption: none", StringComparison.Ordinal);
        const string Begin = "-----BEGIN OPENSSH PRIVATE KEY-----";
        var at = text.IndexOf(Begin, StringComparison.Ordinal);
        if (at < 0) return false;
        // "openssh-key-v1\0", then the cipher name as an SSH string (uint32 length): unencrypted is length 4, "none". 32 base64 chars = 24 bytes.
        Span<char> head = stackalloc char[32];
        var n = 0;
        for (var i = at + Begin.Length; i < text.Length && n < head.Length; i++)
            if (!char.IsWhiteSpace(text[i])) head[n++] = text[i];
        Span<byte> bytes = stackalloc byte[24];
        return n < head.Length || !Convert.TryFromBase64Chars(head, bytes, out _) || !bytes[15..23].SequenceEqual("\0\0\0\u0004none"u8);
    }

    /// <summary>Keyboard-interactive: the stored password answers the first hidden password prompt; anything else goes to <see cref="Prompt"/>.</summary>
    KeyboardInteractiveAuthenticationMethod Interactive(SshTarget t, string? password, StrongBox<bool> prompted)
    {
        var method = new KeyboardInteractiveAuthenticationMethod(t.User);
        var passwordUsed = false;
        method.AuthenticationPrompt += (_, e) =>
        {
            foreach (var p in e.Prompts)
            {
                if (!passwordUsed && !p.IsEchoed && !string.IsNullOrEmpty(password) && p.Request.Contains("password", StringComparison.OrdinalIgnoreCase))
                {
                    (p.Response, passwordUsed) = (password, true);
                    continue;
                }
                // NOTE: SSH.NET raises this synchronously on its connect thread (a pool thread, never the UI one: every entry point runs in
                // Task.Run), so the answer is waited for here. An async prompt API in SSH.NET would remove the wait.
                prompted.Value = true;
                p.Response = Prompt?.Invoke(new SshPrompt(t.Name, e.Instruction, p.Request, p.IsEchoed)).GetAwaiter().GetResult() ?? "";
            }
        };
        return method;
    }

    // ---- SFTP, tests, commands, tunnels ----

    /// <summary>An SFTP session to <paramref name="target"/> (its own connection, through the pooled jump hosts). Dispose it when done.</summary>
    public Task<SftpLease> OpenSftpAsync(SshTarget target, CancellationToken ct = default) => Task.Run(async () =>
    {
        var chain = await OpenChainAsync(target, info => new SftpClient(info), ct).ConfigureAwait(false);
        return new SftpLease(chain.Client, chain.Close);
    }, ct);

    /// <summary>Connects (not pooled) and disconnects: the server's version string ("SSH-2.0-OpenSSH_9.6").</summary>
    public Task<string> TestAsync(SshTarget target, CancellationToken ct = default) => Task.Run(async () =>
    {
        var chain = await OpenChainAsync(target, info => new SshClient(info), ct).ConfigureAwait(false);
        try { return chain.Client.ConnectionInfo.ServerVersion ?? ""; }
        finally { chain.Close(); }
    }, ct);

    /// <summary>Runs <paramref name="command"/> on the pooled connection: its output, error output and exit code.</summary>
    public async Task<SshExecResult> RunAsync(SshTarget target, string command, CancellationToken ct = default)
    {
        using var lease = await ConnectAsync(target, ct).ConfigureAwait(false);
        return await lease.Client.RunAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Starts a saved port forward on the pooled connection; dispose the tunnel to stop it.</summary>
    /// <exception cref="SocketException">The local port is taken.</exception>
    public async Task<SshTunnel> StartTunnelAsync(SshTarget target, HostTunnel spec, CancellationToken ct = default)
    {
        var lease = await ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var bind = string.IsNullOrWhiteSpace(spec.BindAddress) ? "127.0.0.1" : spec.BindAddress.Trim();
            var to = string.IsNullOrWhiteSpace(spec.TargetHost) ? "127.0.0.1" : spec.TargetHost.Trim();
            ForwardedPort port = spec.Kind switch
            {
                TunnelKind.Local => new ForwardedPortLocal(bind, (uint)spec.BindPort, to, (uint)(spec.TargetPort ?? 0)),
                TunnelKind.Remote => new ForwardedPortRemote(bind, (uint)spec.BindPort, to, (uint)(spec.TargetPort ?? 0)),
                _ => new ForwardedPortDynamic(bind, (uint)spec.BindPort),
            };
            lease.Client.AddForwardedPort(port);
            try { port.Start(); }
            catch
            {
                lease.Client.RemoveForwardedPort(port);
                port.Dispose();
                throw;
            }
            return new SshTunnel(lease, port, spec);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Is <paramref name="host"/>:<paramref name="port"/> accepting TCP connections? A cheap reachability check (no SSH).</summary>
    public static async Task<bool> ProbeAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException && !ct.IsCancellationRequested) { return false; }
    }

    // ---- Errors ----

    /// <summary>What connecting, running a command or forwarding may throw (catch filters).</summary>
    public static bool IsConnectError(Exception ex) => ex is SshException or SocketException or IOException or TimeoutException or OperationCanceledException
        or InvalidOperationException or ArgumentException or UnauthorizedAccessException or ProxyException or SshHostKeyException or ObjectDisposedException;

    /// <summary>A sentence for the user.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        SshAuthenticationException => $"Sign-in refused: {ex.Message}",
        SshPassPhraseNullOrEmptyException => "The private key is encrypted: enter its passphrase.",
        SshOperationTimeoutException or OperationCanceledException => "Timed out.",
        SocketException s => s.SocketErrorCode switch
        {
            SocketError.ConnectionRefused => "Connection refused (nothing listens on that port).",
            SocketError.HostNotFound or SocketError.NoData => "Host not found.",
            SocketError.AddressAlreadyInUse => "That local port is already in use.",
            _ => s.Message,
        },
        FileNotFoundException f => $"Key file not found: {f.FileName}",
        _ => ex.Message,
    };

    /// <summary>Closes every connection (leases still out become dead).</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var entry in _pool.Values.ToList())
            {
                entry.Refs = 0;
                Retire(entry);
            }
        }
    }
}

/// <summary>A use of a pooled connection: <see cref="Client"/> stays connected until every lease of it is disposed (and a while after).</summary>
public sealed class SshLease : IDisposable
{
    readonly SshConnections _owner;
    readonly object _handle;
    int _disposed;

    internal SshLease(SshConnections owner, object handle, SshClient client, SshTarget target) => (_owner, _handle, Client, Target) = (owner, handle, client, target);

    public SshClient Client { get; }
    public SshTarget Target { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.Release(_handle);
    }
}

/// <summary>An SFTP session; disposing it disconnects (and releases the jump hosts it went through).</summary>
public sealed class SftpLease(SftpClient client, Action close) : IDisposable
{
    int _disposed;

    public SftpClient Client { get; } = client;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) close();
    }
}

/// <summary>A running port forward. <see cref="Failed"/> fires (any thread) when its connection drops or it stops listening,
/// <see cref="ForwardFailed"/> when one connection through it fails (its target refused, say) and it goes on.</summary>
public sealed class SshTunnel : IDisposable
{
    readonly SshLease _lease;
    readonly ForwardedPort _port;
    int _disposed;

    internal SshTunnel(SshLease lease, ForwardedPort port, HostTunnel spec)
    {
        (_lease, _port, Spec) = (lease, port, spec);
        port.Exception += (_, e) => (IsRunning ? ForwardFailed : Failed)?.Invoke(e.Exception);
        lease.Client.ErrorOccurred += (_, e) => Failed?.Invoke(e.Exception);
    }

    public HostTunnel Spec { get; }
    public SshTarget Target => _lease.Target;
    public bool IsRunning => _disposed == 0 && _port.IsStarted && SshConnections.Alive(_lease.Client);

    /// <summary>The port actually listened on (the bound one, when 0 asked for any).</summary>
    public int BoundPort => _port switch
    {
        ForwardedPortLocal l => (int)l.BoundPort,
        ForwardedPortRemote r => (int)r.BoundPort,
        ForwardedPortDynamic d => (int)d.BoundPort,
        _ => Spec.BindPort,
    };

    public event Action<Exception>? Failed;
    public event Action<Exception>? ForwardFailed;

    /// <summary>Stops listening and waits for open forwarded channels to close (up to the connection's channel timeout): call off the UI thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (_port.IsStarted) _port.Stop();
            _lease.Client.RemoveForwardedPort(_port);
            _port.Dispose();
        }
        catch (Exception ex) when (SshConnections.IsConnectError(ex)) { }
        _lease.Dispose();
    }
}

/// <summary>A finished command: exit code (null when the server sent none, e.g. killed by a signal), output and error output.</summary>
public sealed record SshExecResult(int? ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Running commands over a connected <see cref="SshClient"/>.</summary>
public static class SshExec
{
    /// <summary>Runs <paramref name="command"/> to the end; cancelling signals the remote command.</summary>
    public static async Task<SshExecResult> RunAsync(this SshClient client, string command, CancellationToken ct = default)
    {
        using var cmd = client.CreateCommand(command);
        await cmd.ExecuteAsync(ct).ConfigureAwait(false);
        return new SshExecResult(cmd.ExitStatus, cmd.Result, cmd.Error);
    }

    /// <summary>Runs <paramref name="command"/>, handing each line of output and of error output over as it arrives (pool threads); returns the exit code.</summary>
    public static async Task<int?> StreamAsync(this SshClient client, string command, Action<string> output, Action<string> error, CancellationToken ct = default)
    {
        using var cmd = client.CreateCommand(command);
        var run = cmd.ExecuteAsync(ct);
        await Task.WhenAll(Pump(cmd.OutputStream, output, ct), Pump(cmd.ExtendedOutputStream, error, ct), run).ConfigureAwait(false);
        return cmd.ExitStatus;
    }

    static async Task Pump(Stream stream, Action<string> line, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } text) line(text);
    }
}
