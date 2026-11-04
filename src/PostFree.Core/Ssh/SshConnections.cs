using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PostFree.Core.Ssh;

/// <summary>A host key that isn't trusted yet (Unknown) or differs from the trusted one (Changed): the question the UI asks.</summary>
public sealed record HostKeyQuestion(string HostName, HostKeyInfo Key, HostKeyStatus Status);

/// <summary>A keyboard-interactive prompt the stored password doesn't answer (a one-time code, a second factor).</summary>
public sealed record SshPrompt(string HostName, string Instruction, string Request, bool Echo);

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
            for (var attempt = 0; ; attempt++)
            {
                HostKeyInfo? rejected = null;
                var status = HostKeyStatus.Trusted;
                var client = create(Info(t, host, port));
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
                    if (attempt > 0 || ConfirmHostKey is not { } confirm || !await confirm(question).ConfigureAwait(false))
                        throw new SshHostKeyException(t.Name, rejected, status, ex);
                    KnownHosts.Trust(rejected);
                }
                catch
                {
                    client.Dispose();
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

    ConnectionInfo Info(SshTarget t, string host, int port)
    {
        List<AuthenticationMethod> methods = [];
        switch (t.Auth)
        {
            case SshAuthKind.Password:
                if (!string.IsNullOrEmpty(t.Password)) methods.Add(new PasswordAuthenticationMethod(t.User, t.Password));
                methods.Add(Interactive(t));
                break;
            case SshAuthKind.KeyboardInteractive:
                methods.Add(Interactive(t));
                break;
            case SshAuthKind.PrivateKey:
                if (t.KeyPath is null) throw new InvalidOperationException($"{t.Name}: no private key file is set.");
                methods.Add(new PrivateKeyAuthenticationMethod(t.User, string.IsNullOrEmpty(t.Passphrase) ? new PrivateKeyFile(t.KeyPath) : new PrivateKeyFile(t.KeyPath, t.Passphrase)));
                break;
            default:
                if (DefaultKeys(t.Passphrase) is { Length: > 0 } keys) methods.Add(new PrivateKeyAuthenticationMethod(t.User, keys));
                methods.Add(Interactive(t));
                break;
        }
        return new ConnectionInfo(host, port, t.User, [.. methods]) { Timeout = Timeout };
    }

    /// <summary>~/.ssh/id_ed25519, id_ecdsa and id_rsa that exist and open (with the passphrase, if one is stored).</summary>
    static IPrivateKeySource[] DefaultKeys(string? passphrase)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        List<IPrivateKeySource> keys = [];
        foreach (var name in (string[])["id_ed25519", "id_ecdsa", "id_rsa"])
        {
            var file = Path.Combine(dir, name);
            if (!File.Exists(file)) continue;
            try { keys.Add(string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(file) : new PrivateKeyFile(file, passphrase)); }
            catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException or InvalidOperationException) { } // encrypted without a passphrase, unsupported
        }
        return [.. keys];
    }

    /// <summary>Keyboard-interactive: the stored password answers the first hidden password prompt; anything else goes to <see cref="Prompt"/>.</summary>
    KeyboardInteractiveAuthenticationMethod Interactive(SshTarget t)
    {
        var method = new KeyboardInteractiveAuthenticationMethod(t.User);
        var passwordUsed = false;
        method.AuthenticationPrompt += (_, e) =>
        {
            foreach (var p in e.Prompts)
            {
                if (!passwordUsed && !p.IsEchoed && !string.IsNullOrEmpty(t.Password) && p.Request.Contains("password", StringComparison.OrdinalIgnoreCase))
                {
                    (p.Response, passwordUsed) = (t.Password, true);
                    continue;
                }
                // NOTE: SSH.NET raises this synchronously on its connect thread (a pool thread, never the UI one: every entry point runs in
                // Task.Run), so the answer is waited for here. An async prompt API in SSH.NET would remove the wait.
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

/// <summary>A running port forward. <see cref="Failed"/> fires (any thread) when its connection drops or a forward breaks.</summary>
public sealed class SshTunnel : IDisposable
{
    readonly SshLease _lease;
    readonly ForwardedPort _port;
    int _disposed;

    internal SshTunnel(SshLease lease, ForwardedPort port, HostTunnel spec)
    {
        (_lease, _port, Spec) = (lease, port, spec);
        port.Exception += (_, e) => Failed?.Invoke(e.Exception);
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
