using System.Buffers.Binary;
using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PostFree.Core.Vnc;

/// <summary>The server refused the password (or wants one this client can't give).</summary>
public sealed class VncAuthenticationException(string message) : Exception(message);

/// <summary>The remote pointer's shape: premultiplied BGRA rows; <see cref="Width"/> 0 hides the pointer.</summary>
public sealed record VncCursor(int Width, int Height, int HotX, int HotY, uint[] Pixels);

/// <summary>
/// One VNC (RFB 3.8, also 3.3 / 3.7 servers) connection: the handshake (None, VNC authentication, VeNCrypt with X.509 TLS), then a
/// reader thread that decodes framebuffer updates (Raw, CopyRect, Hextile, ZRLE; desktop size, cursor, last-rect and QEMU extended
/// key pseudo-encodings) into <see cref="Framebuffer"/> and asks for the next incremental update after each. Input (keys, pointer,
/// clipboard) is queued from any thread and written by one writer, batched. Events are raised on the reader thread. One connection
/// per instance: reconnecting is a new client.
/// </summary>
// NOTE: Tight (and its JPEG) is not requested: QEMU, TigerVNC and x11vnc all speak ZRLE, which is lossless and needs only zlib.
// Add Tight with a JPEG decoder from the UI layer if bandwidth over slow links matters.
// NOTE: VeNCrypt's anonymous TLS sub-types (TLSNone, TLSVnc) need anonymous Diffie-Hellman suites .NET's TLS doesn't offer, and the
// *Plain sub-types need a user name this client has no field for; X509None / X509Vnc and the plain None / VNC sub-types work.
// NOTE: the guest's resolution is followed, never set: the tab's size isn't sent (SetDesktopSize), so a guest that could resize to
// the tab keeps its own mode. Send it on tab resize when ExtendedDesktopSize servers (TigerVNC, QEMU with a virtio GPU) matter.
// NOTE: no keep-alive: a connection that dies silently (no FIN, no RST) shows as connected until TCP gives up on a write.
public sealed class VncClient : IDisposable
{
    const int Raw = 0, CopyRect = 1, Hextile = 5, Zrle = 16;
    const int DesktopSize = -223, LastRect = -224, CursorShape = -239, QemuExtendedKey = -258, ExtendedDesktopSize = -308;

    /// <summary>Preference order (the server uses the first it supports for each rectangle); then the pseudo-encodings.</summary>
    static readonly int[] Encodings = [CopyRect, Zrle, Hextile, Raw, DesktopSize, ExtendedDesktopSize, CursorShape, LastRect, QemuExtendedKey];

    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(20);

    readonly CancellationTokenSource _cts = new();
    readonly Lock _sendLock = new();
    readonly SemaphoreSlim _sendSignal = new(0);
    byte[] _pending = new byte[512], _sending = new byte[512];
    int _pendingLength;
    Stream? _stream;
    RfbReader? _reader;
    uint[] _rect = [];
    byte[] _compressed = [];
    ZrleInflater? _zrle;
    bool _extendedKeys;
    int _disposed, _ended;

    public VncFramebuffer Framebuffer { get; } = new();
    public string DesktopName { get; private set; } = "";

    /// <summary>The server takes QEMU extended key events: keys go as scancodes, whatever the local keyboard layout.</summary>
    public bool SupportsExtendedKeys => Volatile.Read(ref _extendedKeys);

    /// <summary>A framebuffer update was applied (reader thread). Coalesce: the next one may follow within a millisecond.</summary>
    public event Action? FrameUpdated;

    /// <summary>The remote pointer changed shape (reader thread).</summary>
    public event Action<VncCursor>? CursorChanged;

    /// <summary>The remote clipboard's text (reader thread).</summary>
    public event Action<string>? ClipboardReceived;

    /// <summary>The connection ended by itself (not by <see cref="Dispose"/>), with why. Raised once, on a background thread.</summary>
    public event Action<Exception>? Disconnected;

    /// <summary>Connects, authenticates and starts receiving the screen. Throws <see cref="VncAuthenticationException"/> for a refused password.</summary>
    public async Task ConnectAsync(VncTarget target, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        linked.CancelAfter(HandshakeTimeout);
        try
        {
            _stream = await target.OpenAsync(linked.Token).ConfigureAwait(false);
            // The handshake reads block (its own pool thread); cancelling closes the stream under them.
            await using (linked.Token.Register(static s => ((VncClient)s!)._stream?.Dispose(), this).ConfigureAwait(false))
                await Task.Run(() => Handshake(target), linked.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (linked.IsCancellationRequested && e is not VncAuthenticationException)
        {
            _stream?.Dispose();
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            throw new TimeoutException($"{target} didn't answer as a VNC server within {HandshakeTimeout.TotalSeconds:0} seconds.", e);
        }
        catch
        {
            _stream?.Dispose();
            throw;
        }
        new Thread(ReadLoop) { IsBackground = true, Name = "VNC reader" }.Start();
        _ = WriteLoopAsync();
    }

    // ---- Handshake ----

    void Handshake(VncTarget target)
    {
        var r = _reader = new RfbReader(_stream!);
        Span<byte> version = stackalloc byte[12];
        r.Read(version);
        if (!version.StartsWith("RFB "u8) || version[7] != '.' ||
            !int.TryParse(version[4..7], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(version[8..11], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
            throw new InvalidDataException($"{target} is not a VNC server.");
        var use = major > 3 || minor >= 8 ? 8 : minor >= 7 ? 7 : 3; // Apple's 3.889 is a 3.8
        WriteNow(Encoding.ASCII.GetBytes($"RFB 003.00{use}\n"));

        int type;
        if (use == 3)
        {
            type = (int)r.U32();
            if (type == 0) throw new IOException("The VNC server refused the connection: " + r.Text(r.U32()));
        }
        else
        {
            int count = r.U8();
            if (count == 0) throw new IOException("The VNC server refused the connection: " + r.Text(r.U32()));
            var types = new byte[count];
            r.Read(types);
            type = types.Contains((byte)1) ? 1 : types.Contains((byte)2) ? 2 : types.Contains((byte)19) ? 19
                : throw new NotSupportedException($"The VNC server offers only security types this client doesn't support ({string.Join(", ", types)}).");
            WriteNow([(byte)type]);
        }
        if (type is not (1 or 2 or 19)) throw new NotSupportedException($"The VNC server wants security type {type}, which this client doesn't support.");

        var vncAuth = type == 19 ? VeNCrypt(target) : type == 2;
        if (vncAuth)
        {
            Span<byte> challenge = stackalloc byte[16];
            r.Read(challenge);
            if (string.IsNullOrEmpty(target.Password)) throw new VncAuthenticationException("The VNC server asks for a password.");
            WriteNow(AuthResponse(challenge, target.Password));
        }
        if (use >= 8 || vncAuth || type == 19)
        {
            if (r.U32() != 0)
            {
                var reason = use >= 8 ? r.Text(r.U32()) : "";
                throw new VncAuthenticationException(reason.Length > 0 ? $"The VNC server refused the sign-in: {reason}" : "The VNC server refused the password.");
            }
        }

        WriteNow([1]); // ClientInit: share the desktop with other viewers
        int width = r.U16(), height = r.U16();
        r.Skip(16); // the server's pixel format: replaced below
        DesktopName = r.Text(r.U32());
        Framebuffer.Resize(width, height);

        // SetPixelFormat: 32 bpp, depth 24, little-endian true colour, red 16 / green 8 / blue 0 → BGRX in memory.
        WriteNow([0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0]);
        var encodings = new byte[4 + Encodings.Length * 4];
        encodings[0] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(encodings.AsSpan(2), (ushort)Encodings.Length);
        for (var i = 0; i < Encodings.Length; i++) BinaryPrimitives.WriteInt32BigEndian(encodings.AsSpan(4 + i * 4), Encodings[i]);
        WriteNow(encodings);
        WriteNow(UpdateRequest(incremental: false));
    }

    /// <summary>VeNCrypt 0.2: picks a sub-type (TLS first) and starts TLS for the X.509 ones. True when VNC authentication follows.</summary>
    bool VeNCrypt(VncTarget target)
    {
        var r = _reader!;
        int major = r.U8(), minor = r.U8();
        if (major != 0 || minor < 2) throw new NotSupportedException($"VeNCrypt {major}.{minor} is not supported.");
        WriteNow([0, 2]);
        if (r.U8() != 0) throw new IOException("The VNC server refused VeNCrypt 0.2.");
        var offered = new uint[r.U8()];
        for (var i = 0; i < offered.Length; i++) offered[i] = r.U32();
        uint[] order = string.IsNullOrEmpty(target.Password) ? [260, 1, 261, 2] : [261, 260, 2, 1]; // X509None, None, X509Vnc, VNC
        var pick = order.FirstOrDefault(offered.Contains);
        if (pick == 0) throw new NotSupportedException($"The VNC server offers only VeNCrypt sub-types this client doesn't support ({string.Join(", ", offered)}).");
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, pick);
        WriteNow(b);
        if (pick >= 260)
        {
            if (r.U8() != 1) throw new IOException("The VNC server refused the TLS sub-type.");
            if (!r.IsDrained) throw new InvalidDataException("The VNC server sent data before TLS started.");
            var ssl = new SslStream(_stream!, leaveInnerStreamOpen: false, (_, cert, _, errors) =>
                errors == SslPolicyErrors.None || target.ValidateCertificate?.Invoke(cert as X509Certificate2) == true);
            ssl.AuthenticateAsClient(target.Host);
            _stream = r.Stream = ssl;
        }
        return pick is 2 or 261;
    }

    /// <summary>VNC authentication: the challenge DES-encrypted with the password (8 bytes, zero padded) as the key, each byte's bits reversed.</summary>
    // NOTE: .NET's DES refuses its weak keys, among them the all-zero key an empty password makes; such a password fails with a
    // message instead of authenticating. A table-driven DES would lift it, for servers configured with an empty VNC password.
    internal static byte[] AuthResponse(ReadOnlySpan<byte> challenge, string password)
    {
        var key = new byte[8];
        for (var i = 0; i < 8 && i < password.Length; i++)
        {
            var c = (byte)password[i];
            key[i] = (byte)((c * 0x0202020202UL & 0x010884422010UL) % 1023); // bit reversal
        }
        try
        {
            using var des = DES.Create();
            des.Key = key;
            return des.EncryptEcb(challenge, PaddingMode.None);
        }
        catch (CryptographicException e)
        {
            throw new VncAuthenticationException($"This password can't be used for VNC authentication ({e.Message}).");
        }
    }

    void WriteNow(ReadOnlySpan<byte> data)
    {
        _stream!.Write(data);
        _stream.Flush();
    }

    // ---- Receiving ----

    void ReadLoop()
    {
        Exception error;
        try
        {
            while (true) ReadMessage(_reader!);
        }
        catch (Exception e)
        {
            error = e is IndexOutOfRangeException ? new InvalidDataException("The VNC server sent a malformed update.", e) : e;
        }
        _zrle?.Dispose();
        End(error);
    }

    void ReadMessage(RfbReader r)
    {
        switch (r.U8())
        {
            case 0: // FramebufferUpdate
                r.Skip(1);
                int count = r.U16();
                for (var i = 0; i < count; i++)
                {
                    int x = r.U16(), y = r.U16(), w = r.U16(), h = r.U16(), encoding = (int)r.U32();
                    if (encoding == LastRect) break;
                    ReadRect(r, x, y, w, h, encoding);
                }
                FrameUpdated?.Invoke();
                Send(UpdateRequest(incremental: true));
                break;
            case 1: // SetColourMapEntries: not used with true colour
                r.Skip(3);
                r.Skip(r.U16() * 6L);
                break;
            case 2: // Bell
                break;
            case 3: // ServerCutText
                r.Skip(3);
                var text = r.Text(r.U32());
                ClipboardReceived?.Invoke(text);
                break;
            case var other:
                throw new InvalidDataException($"The VNC server sent an unknown message ({other}).");
        }
    }

    Span<uint> Rect(int pixels)
    {
        if (_rect.Length < pixels) _rect = new uint[pixels];
        return _rect.AsSpan(0, pixels);
    }

    void ReadRect(RfbReader r, int x, int y, int w, int h, int encoding)
    {
        switch (encoding)
        {
            case Raw:
            {
                var pixels = Rect(w * h);
                r.ReadPixels(pixels);
                Framebuffer.Blit(x, y, w, h, pixels);
                break;
            }
            case CopyRect:
                int sx = r.U16(), sy = r.U16();
                Framebuffer.Copy(sx, sy, x, y, w, h);
                break;
            case Hextile:
            {
                var pixels = Rect(w * h);
                VncDecoders.Hextile(r, pixels, w, h);
                Framebuffer.Blit(x, y, w, h, pixels);
                break;
            }
            case Zrle:
            {
                var length = (int)r.U32();
                if (length is < 0 or > 64 * 1024 * 1024) throw new InvalidDataException($"A {length}-byte ZRLE rectangle is too large.");
                if (_compressed.Length < length) _compressed = new byte[length];
                r.Read(_compressed.AsSpan(0, length));
                var pixels = Rect(w * h);
                VncDecoders.Zrle((_zrle ??= new()).Inflate(_compressed, length), pixels, w, h);
                Framebuffer.Blit(x, y, w, h, pixels);
                break;
            }
            case DesktopSize:
                Framebuffer.Resize(w, h);
                break;
            case ExtendedDesktopSize:
                int screens = r.U8();
                r.Skip(3 + screens * 16L);
                if (y == 0) Framebuffer.Resize(w, h); // y is the status: non-zero answers a failed resize request (never sent)
                break;
            case CursorShape:
            {
                var pixels = new uint[w * h];
                r.ReadPixels(pixels);
                var mask = new byte[(w + 7) / 8 * h];
                r.Read(mask);
                CursorChanged?.Invoke(new VncCursor(w, h, x, y, VncDecoders.Cursor(pixels, mask, w, h)));
                break;
            }
            case QemuExtendedKey:
                Volatile.Write(ref _extendedKeys, true);
                break;
            default:
                throw new NotSupportedException($"The VNC server sent encoding {encoding}, which wasn't asked for.");
        }
    }

    byte[] UpdateRequest(bool incremental)
    {
        var m = new byte[10];
        m[0] = 3;
        m[1] = incremental ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(6), (ushort)Framebuffer.Width);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(8), (ushort)Framebuffer.Height);
        return m;
    }

    // ---- Sending ----

    /// <summary>Queues a message (any thread); the writer sends what has queued up in one write.</summary>
    void Send(ReadOnlySpan<byte> message)
    {
        bool wake;
        lock (_sendLock)
        {
            if (_pendingLength + message.Length > _pending.Length) Array.Resize(ref _pending, Math.Max(_pending.Length * 2, _pendingLength + message.Length));
            message.CopyTo(_pending.AsSpan(_pendingLength));
            wake = _pendingLength == 0;
            _pendingLength += message.Length;
        }
        if (wake) _sendSignal.Release();
    }

    async Task WriteLoopAsync()
    {
        try
        {
            while (true)
            {
                await _sendSignal.WaitAsync(_cts.Token).ConfigureAwait(false);
                int length;
                lock (_sendLock)
                {
                    (_pending, _sending) = (_sending, _pending);
                    (length, _pendingLength) = (_pendingLength, 0);
                }
                if (length == 0) continue;
                await _stream!.WriteAsync(_sending.AsMemory(0, length), _cts.Token).ConfigureAwait(false);
                await _stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception e)
        {
            End(e);
        }
    }

    /// <summary>A pointer event: the position in framebuffer pixels and the buttons held (bit 0 left, 1 middle, 2 right, 3/4 wheel up/down, 5/6 wheel left/right).</summary>
    public void SendPointer(int x, int y, int buttons)
    {
        Span<byte> m = stackalloc byte[6];
        m[0] = 5;
        m[1] = (byte)buttons;
        BinaryPrimitives.WriteUInt16BigEndian(m[2..], (ushort)Math.Clamp(x, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(m[4..], (ushort)Math.Clamp(y, 0, ushort.MaxValue));
        Send(m);
    }

    /// <summary>
    /// A key press or release: as the XT <paramref name="scancode"/> (0xE0xx for extended keys) when the server takes QEMU extended
    /// key events and the key has one, otherwise as the X11 <paramref name="keysym"/> (skipped when that is 0).
    /// </summary>
    public void SendKey(uint keysym, int scancode, bool down)
    {
        if (SupportsExtendedKeys && scancode != 0)
        {
            Span<byte> m = stackalloc byte[12];
            m[0] = 255; // QEMU client message
            m[1] = 0; // extended key event
            BinaryPrimitives.WriteUInt16BigEndian(m[2..], down ? (ushort)1 : (ushort)0);
            BinaryPrimitives.WriteUInt32BigEndian(m[4..], keysym);
            BinaryPrimitives.WriteUInt32BigEndian(m[8..], (uint)(scancode > 0xFF ? 0x80 | (scancode & 0x7F) : scancode)); // QEMU folds the E0 prefix into the high bit
            Send(m);
        }
        else if (keysym != 0)
        {
            Span<byte> m = stackalloc byte[8];
            m[0] = 4;
            m[1] = down ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt32BigEndian(m[4..], keysym);
            Send(m);
        }
    }

    /// <summary>Ctrl+Alt+Del on the remote machine (the local one keeps the real chord to itself).</summary>
    public void SendCtrlAltDel()
    {
        (uint Keysym, int Scancode)[] keys = [(0xFFE3, 0x1D), (0xFFE9, 0x38), (0xFFFF, 0xE053)]; // Control_L, Alt_L, Delete
        foreach (var (keysym, scancode) in keys) SendKey(keysym, scancode, down: true);
        for (var i = keys.Length - 1; i >= 0; i--) SendKey(keys[i].Keysym, keys[i].Scancode, down: false);
    }

    /// <summary>Puts text on the remote clipboard (Latin-1: other characters become '?'; line ends become LF).</summary>
    public void SendClipboard(string text)
    {
        var bytes = Encoding.Latin1.GetBytes(text.ReplaceLineEndings("\n"));
        var m = new byte[8 + bytes.Length];
        m[0] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(4), (uint)bytes.Length);
        bytes.CopyTo(m, 8);
        Send(m);
    }

    // ---- Ending ----

    void End(Exception error)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return;
        _cts.Cancel();
        _stream?.Dispose();
        if (Volatile.Read(ref _disposed) == 0) Disconnected?.Invoke(error);
    }

    /// <summary>Closes the connection; no <see cref="Disconnected"/> follows.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _stream?.Dispose();
    }
}
