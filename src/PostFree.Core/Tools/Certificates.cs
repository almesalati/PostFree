using System.Formats.Asn1;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PostFree.Core.Tools;

/// <summary>X.509 certificate, chain, CSR and TLS endpoint inspection, and self-signed certificate / CSR generation.</summary>
public static class Certificates
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly TimeSpan TlsTimeout = TimeSpan.FromSeconds(5);

    // ---- Loading ----

    /// <summary>Certificates from PEM (one or many), base64 DER, or base64 PKCS#12 (with <paramref name="password"/>).</summary>
    public static List<X509Certificate2> Load(string input, string? password)
    {
        if (input.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            var certs = PemBlocks(input, "CERTIFICATE").Select(X509CertificateLoader.LoadCertificate).ToList();
            return certs.Count > 0 ? certs : throw new FormatException("No -----BEGIN CERTIFICATE----- block found.");
        }
        var der = Convert.FromBase64String(input.Trim());
        try { return [X509CertificateLoader.LoadCertificate(der)]; }
        catch (CryptographicException) when (der.Length > 0)
        {
            // Not a DER certificate: a PKCS#12 bundle. The key isn't needed; on Windows an ephemeral set keeps it off disk.
            var flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
            var collection = X509CertificateLoader.LoadPkcs12Collection(der, password, flags);
            return collection.Count > 0 ? [.. collection] : throw new FormatException("The PKCS#12 bundle has no certificates.");
        }
    }

    /// <summary>The decoded bodies of every PEM block with this label.</summary>
    internal static List<byte[]> PemBlocks(string text, string label)
    {
        var list = new List<byte[]>();
        var span = text.AsSpan();
        while (PemEncoding.TryFind(span, out var f))
        {
            if (span[f.Label].SequenceEqual(label))
            {
                var bytes = new byte[f.DecodedDataLength];
                if (!Convert.TryFromBase64Chars(span[f.Base64Data], bytes, out var n)) throw new FormatException("Bad base64 in a PEM block.");
                list.Add(n == bytes.Length ? bytes : bytes[..n]);
            }
            span = span[f.Location.End..];
        }
        return list;
    }

    // ---- Inspector ----

    public static ToolResult Inspect(string input, string? password)
    {
        var certs = Load(input, password);
        try
        {
            var fields = new List<KeyValuePair<string, string>>();
            var sb = new StringBuilder();
            using var chain = BuildChain(certs);
            var ordered = chain.ChainElements.Select(e => e.Certificate).ToList();
            ordered.AddRange(certs.Where(c => !ordered.Any(o => o.RawDataMemory.Span.SequenceEqual(c.RawDataMemory.Span))));
            fields.Add(new("Chain", ChainSummary(chain)));
            for (var i = 0; i < ordered.Count; i++)
            {
                if (i > 0) sb.Append('\n');
                Describe(ordered[i], ordered.Count > 1 ? $"[{i}] " : "", fields, sb);
            }
            sb.Append("\nChain: ").Append(ChainSummary(chain)).Append('\n');
            foreach (var e in chain.ChainElements)
                sb.Append("  ").Append(e.Certificate.Subject).Append(e.ChainElementStatus.Length == 0 ? "" : " (" + Statuses(e.ChainElementStatus) + ")").Append('\n');
            return new(sb.ToString(), fields);
        }
        finally
        {
            foreach (var c in certs) c.Dispose();
        }
    }

    /// <summary>Builds the chain of the leaf (the certificate that issued none of the others) with the rest as intermediates.
    /// A pasted self-signed root becomes the only trust anchor; without one the system store is used. No downloads, no revocation
    /// checks: inspection stays offline. NOTE: revocation (OCSP/CRL) is not checked; that needs the network.</summary>
    static X509Chain BuildChain(List<X509Certificate2> certs)
    {
        var leaf = certs.FirstOrDefault(c => !certs.Any(o => o != c && o.IssuerName.RawData.AsSpan().SequenceEqual(c.SubjectName.RawData))) ?? certs[0];
        var chain = new X509Chain();
        var p = chain.ChainPolicy;
        p.RevocationMode = X509RevocationMode.NoCheck;
        p.DisableCertificateDownloads = true;
        var roots = certs.Where(SelfSigned).ToArray();
        if (roots.Length > 0)
        {
            p.TrustMode = X509ChainTrustMode.CustomRootTrust;
            p.CustomTrustStore.AddRange(roots);
        }
        foreach (var c in certs) if (c != leaf && !SelfSigned(c)) p.ExtraStore.Add(c);
        chain.Build(leaf);
        return chain;
    }

    static string ChainSummary(X509Chain chain) =>
        (chain.ChainStatus.Length == 0 ? "valid" : Statuses(chain.ChainStatus))
        + $" ({chain.ChainElements.Count} element{(chain.ChainElements.Count == 1 ? "" : "s")}, "
        + (chain.ChainPolicy.TrustMode == X509ChainTrustMode.CustomRootTrust ? "trusting the pasted root)" : "system trust store)");

    static string Statuses(X509ChainStatus[] statuses) =>
        string.Join("; ", statuses.Select(s => s.StatusInformation.Trim() is { Length: > 0 } info ? $"{s.Status}: {info}" : s.Status.ToString()));

    internal static bool SelfSigned(X509Certificate2 c)
    {
        if (!c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData)) return false;
        // Same name and, when both are present, the authority key id is the subject key id. NOTE: the signature itself isn't verified.
        var ski = c.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault()?.SubjectKeyIdentifierBytes;
        var aki = c.Extensions.OfType<X509AuthorityKeyIdentifierExtension>().FirstOrDefault()?.KeyIdentifier;
        return ski is null || aki is null || ski.Value.Span.SequenceEqual(aki.Value.Span);
    }

    /// <summary>Adds <paramref name="c"/>'s fields (keys prefixed) and an openssl-x509-style text dump.</summary>
    internal static void Describe(X509Certificate2 c, string prefix, List<KeyValuePair<string, string>> fields, StringBuilder sb)
    {
        void F(string k, string v) { if (v.Length > 0) fields.Add(new(prefix + k, v)); }
        var now = DateTime.UtcNow;
        var (notBefore, notAfter) = (c.NotBefore.ToUniversalTime(), c.NotAfter.ToUniversalTime());
        var daysLeft = (int)Math.Floor((notAfter - now).TotalDays);
        var expired = notAfter < now;
        var san = c.Extensions["2.5.29.17"] is { } sanExt ? SubjectAltNames(sanExt.RawData) : [];
        var ku = c.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        var eku = c.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        var bc = c.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
        var serial = Colons(Convert.FromHexString(c.SerialNumber));
        var sigAlg = c.SignatureAlgorithm.FriendlyName ?? c.SignatureAlgorithm.Value ?? "";
        var key = KeyInfo(c.PublicKey);
        var sha1 = Colons(Convert.FromHexString(c.Thumbprint));
        var sha256 = Colons(c.GetCertHash(HashAlgorithmName.SHA256));
        var ca = bc is { CertificateAuthority: true } ? "CA" + (bc.HasPathLengthConstraint ? $", path length {bc.PathLengthConstraint}" : "") : bc is null ? "" : "not a CA";

        F("Subject", c.Subject);
        F("Issuer", c.Issuer);
        F("SANs", string.Join(", ", san));
        F("Serial", serial);
        F("Not before", Date(notBefore));
        F("Not after", Date(notAfter));
        F("Days left", expired ? $"expired {-daysLeft} days ago" : daysLeft.ToString(Inv));
        F("Expired", expired ? "yes" : notBefore > now ? "not yet valid" : "no");
        F("Signature algorithm", sigAlg);
        F("Public key", key);
        F("Key usage", ku is null ? "" : ku.KeyUsages.ToString());
        F("Extended key usage", eku is null ? "" : string.Join(", ", eku.EnhancedKeyUsages.Cast<Oid>().Select(OidName)));
        F("Basic constraints", ca);
        F("Self-signed", SelfSigned(c) ? "yes" : "no");
        F("SHA-1 fingerprint", sha1);
        F("SHA-256 fingerprint", sha256);
        if (c.HasPrivateKey) F("Private key", "included");

        sb.Append("Certificate:\n    Data:\n");
        sb.Append("        Version: ").Append(c.Version).Append(" (0x").Append((c.Version - 1).ToString("x", Inv)).Append(")\n");
        sb.Append("        Serial Number:\n            ").Append(serial).Append('\n');
        sb.Append("        Signature Algorithm: ").Append(sigAlg).Append('\n');
        sb.Append("        Issuer: ").Append(c.Issuer).Append('\n');
        sb.Append("        Validity\n            Not Before: ").Append(Date(notBefore)).Append("\n            Not After : ").Append(Date(notAfter))
            .Append(expired ? "  (EXPIRED)" : $"  ({daysLeft} days left)").Append('\n');
        sb.Append("        Subject: ").Append(c.Subject).Append('\n');
        sb.Append("        Subject Public Key Info:\n            ").Append(key).Append('\n');
        if (c.Extensions.Count > 0) sb.Append("        X509v3 extensions:\n");
        foreach (var ext in c.Extensions)
        {
            sb.Append("            ").Append(OidName(ext.Oid!)).Append(ext.Critical ? ": critical" : ":").Append("\n                ");
            sb.Append(ext switch
            {
                _ when ext.Oid?.Value == "2.5.29.17" => string.Join(", ", san),
                X509KeyUsageExtension k => k.KeyUsages.ToString(),
                X509EnhancedKeyUsageExtension e => string.Join(", ", e.EnhancedKeyUsages.Cast<Oid>().Select(OidName)),
                X509BasicConstraintsExtension => ca,
                X509SubjectKeyIdentifierExtension s => Colons(s.SubjectKeyIdentifierBytes.Span),
                X509AuthorityKeyIdentifierExtension a when a.KeyIdentifier is { } id => "keyid:" + Colons(id.Span),
                _ => ext.Format(false) is { Length: > 0 } text ? text : $"<{ext.RawData.Length} bytes>",
            }).Append('\n');
        }
        sb.Append("    SHA1 Fingerprint=").Append(sha1).Append('\n');
        sb.Append("    SHA256 Fingerprint=").Append(sha256).Append('\n');
    }

    static string Date(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", Inv);

    static string OidName(Oid oid) => oid.FriendlyName is { Length: > 0 } name ? $"{name} ({oid.Value})" : oid.Value ?? "";

    internal static string Colons(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return "";
        var sb = new StringBuilder(bytes.Length * 3);
        foreach (var b in bytes) sb.Append(b.ToString("X2", Inv)).Append(':');
        return sb.ToString(0, sb.Length - 1);
    }

    /// <summary>GeneralNames of a subjectAltName extension: DNS, IP, email, URI (others by tag).</summary>
    internal static List<string> SubjectAltNames(byte[] raw)
    {
        var names = new List<string>();
        try
        {
            var seq = new AsnReader(raw, AsnEncodingRules.DER).ReadSequence();
            while (seq.HasData)
            {
                var tag = seq.PeekTag();
                if (tag.TagClass != TagClass.ContextSpecific) { seq.ReadEncodedValue(); continue; }
                names.Add(tag.TagValue switch
                {
                    1 => "email:" + seq.ReadCharacterString(UniversalTagNumber.IA5String, tag),
                    2 => "DNS:" + seq.ReadCharacterString(UniversalTagNumber.IA5String, tag),
                    6 => "URI:" + seq.ReadCharacterString(UniversalTagNumber.IA5String, tag),
                    7 => "IP:" + new IPAddress(seq.ReadOctetString(tag)),
                    _ => $"other[{tag.TagValue}]:<{seq.ReadEncodedValue().Length} bytes>",
                });
            }
        }
        catch (AsnContentException e)
        {
            names.Add("<malformed: " + e.Message + ">");
        }
        return names;
    }

    /// <summary>"RSA 2048 bit", "EC P-256", "Ed25519"…</summary>
    internal static string KeyInfo(PublicKey pk)
    {
        switch (pk.Oid.Value)
        {
            case "1.2.840.113549.1.1.1" or "1.2.840.113549.1.1.10":
                using (var rsa = pk.GetRSAPublicKey())
                    return (pk.Oid.Value!.EndsWith("10", StringComparison.Ordinal) ? "RSASSA-PSS " : "RSA ") + (rsa is null ? "" : $"{rsa.KeySize} bit");
            case "1.2.840.10045.2.1":
                return "EC " + Curve(pk.EncodedParameters?.RawData ?? []);
            case "1.3.101.112": return "Ed25519";
            case "1.3.101.113": return "Ed448";
            case "1.3.101.110": return "X25519";
            case "1.3.101.111": return "X448";
            case "1.2.840.10040.4.1":
                using (var dsa = pk.GetDSAPublicKey()) return "DSA " + (dsa is null ? "" : $"{dsa.KeySize} bit");
            default: return OidName(pk.Oid);
        }
    }

    static string Curve(byte[] parameters)
    {
        try
        {
            var oid = new AsnReader(parameters, AsnEncodingRules.DER).ReadObjectIdentifier();
            return oid switch
            {
                "1.2.840.10045.3.1.7" => "P-256",
                "1.3.132.0.34" => "P-384",
                "1.3.132.0.35" => "P-521",
                "1.3.132.0.10" => "secp256k1",
                _ => Oid.FromOidValue(oid, OidGroup.All).FriendlyName ?? oid,
            };
        }
        catch (Exception e) when (e is AsnContentException or CryptographicException)
        {
            return "(explicit or unknown curve)";
        }
    }

    // ---- CSR ----

    public static ToolResult InspectCsr(string input)
    {
        var pem = input.Replace("NEW CERTIFICATE REQUEST", "CERTIFICATE REQUEST", StringComparison.Ordinal);
        CertificateRequest req;
        try
        {
            req = CertificateRequest.LoadSigningRequestPem(pem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
        }
        catch (CryptographicException e)
        {
            return ToolResult.Fail("Not a valid CSR, or its signature doesn't verify: " + e.Message);
        }
        var fields = new List<KeyValuePair<string, string>>();
        void F(string k, string v) { if (v.Length > 0) fields.Add(new(k, v)); }
        var san = req.CertificateExtensions.FirstOrDefault(e => e.Oid?.Value == "2.5.29.17") is { } s ? SubjectAltNames(s.RawData) : [];
        F("Subject", req.SubjectName.Name);
        F("Public key", KeyInfo(req.PublicKey));
        F("SANs", string.Join(", ", san));
        F("Signature", "valid");
        var sb = new StringBuilder("Certificate Request:\n");
        sb.Append("    Subject: ").Append(req.SubjectName.Name).Append('\n');
        sb.Append("    Public Key: ").Append(KeyInfo(req.PublicKey)).Append('\n');
        sb.Append("    Signature: valid\n");
        if (req.CertificateExtensions.Count > 0) sb.Append("    Requested Extensions:\n");
        foreach (var ext in req.CertificateExtensions)
        {
            var isSan = ext.Oid?.Value == "2.5.29.17";
            var text = isSan ? string.Join(", ", san) : ext.Format(false);
            if (!isSan) F(ext.Oid?.FriendlyName ?? ext.Oid?.Value ?? "Extension", text);
            sb.Append("        ").Append(OidName(ext.Oid!)).Append(ext.Critical ? ": critical" : ":").Append("\n            ").Append(text).Append('\n');
        }
        foreach (var attr in req.OtherRequestAttributes)
            sb.Append("    Attribute ").Append(OidName(attr.Oid!)).Append('\n');
        return new(sb.ToString(), fields);
    }

    // ---- Generation ----

    /// <summary>A new key (PKCS#8 PEM) and either a self-signed certificate or a CSR (PEM) from the generator options.</summary>
    public static ToolResult Generate(ToolArgs a, bool csr)
    {
        var days = a.Int("days", 365);
        if (days is < 1 or > 36500) return ToolResult.Fail("Validity must be 1 to 36500 days.");
        var keyType = a.Get("key", "ECDSA P-256");
        using AsymmetricAlgorithm key = keyType switch
        {
            "RSA 2048" => RSA.Create(2048),
            "RSA 3072" => RSA.Create(3072),
            "RSA 4096" => RSA.Create(4096),
            "ECDSA P-384" => ECDsa.Create(ECCurve.NamedCurves.nistP384),
            _ => ECDsa.Create(ECCurve.NamedCurves.nistP256),
        };
        var req = Request(a.Get("cn", "localhost"), a["sans"], key, a.Flag("ca"));
        var keyPem = key.ExportPkcs8PrivateKeyPem();
        if (csr) return new(keyPem + "\n" + req.CreateSigningRequestPem() + "\n", [new("Subject", req.SubjectName.Name), new("Key", keyType)]);
        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(days));
        return new(keyPem + "\n" + cert.ExportCertificatePem() + "\n",
            [new("Subject", cert.Subject), new("Key", keyType), new("Not after", Date(cert.NotAfter.ToUniversalTime())),
             new("SHA-256 fingerprint", Colons(cert.GetCertHash(HashAlgorithmName.SHA256)))]);
    }

    /// <summary>A request for <paramref name="subject"/> (a CN, or a full DN when it holds '='), SANs from a comma list (IPs,
    /// emails and URIs recognized, the rest DNS names), and CA or server/client-auth usages.</summary>
    internal static CertificateRequest Request(string subject, string sans, AsymmetricAlgorithm key, bool isCa)
    {
        X500DistinguishedName dn;
        if (subject.Contains('=', StringComparison.Ordinal)) dn = new(subject);
        else
        {
            var b = new X500DistinguishedNameBuilder();
            b.AddCommonName(subject.Trim());
            dn = b.Build();
        }
        var req = key switch
        {
            RSA rsa => new CertificateRequest(dn, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
            ECDsa ec => new CertificateRequest(dn, ec, ec.KeySize > 256 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256),
            _ => throw new NotSupportedException("Unsupported key type."),
        };
        var names = sans.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length > 0)
        {
            var san = new SubjectAlternativeNameBuilder();
            foreach (var n in names)
            {
                if (IPAddress.TryParse(n, out var ip)) san.AddIpAddress(ip);
                else if (n.Contains("://", StringComparison.Ordinal)) san.AddUri(new Uri(n));
                else if (n.Contains('@', StringComparison.Ordinal)) san.AddEmailAddress(n);
                else san.AddDnsName(n);
            }
            req.CertificateExtensions.Add(san.Build());
        }
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(isCa, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(isCa
            ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature
            : X509KeyUsageFlags.DigitalSignature | (key is RSA ? X509KeyUsageFlags.KeyEncipherment : 0), true));
        if (!isCa)
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        return req;
    }

    // ---- TLS ----

    /// <summary>Connects to <c>host[:port]</c> or a URL (5 s timeout), completes the handshake whatever the certificate's validity,
    /// and reports protocol, cipher suite, ALPN, validation errors and the server's chain.</summary>
    public static async Task<ToolResult> InspectTlsAsync(string input, CancellationToken ct)
    {
        input = input.Trim();
        if (input.Length == 0) return ToolResult.Fail("Enter host[:port] or a URL.");
        if (!Uri.TryCreate(input.Contains("://", StringComparison.Ordinal) ? input : "tls://" + input, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return ToolResult.Fail("Not a host[:port] or URL.");
        var host = uri.IdnHost;
        var port = uri.IsDefaultPort || uri.Port < 0 ? 443 : uri.Port;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TlsTimeout);
        var errors = SslPolicyErrors.None;
        X509ChainStatus[] chainStatus = [];
        List<X509Certificate2> chainCerts = [];
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            using var ssl = new SslStream(tcp.GetStream(), false);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11],
                // Accept every certificate: the point is to report what's wrong with it, not to send anything over the connection.
#pragma warning disable CA5359
                RemoteCertificateValidationCallback = (_, _, chain, policyErrors) =>
                {
                    errors = policyErrors;
                    if (chain is not null)
                    {
                        chainStatus = chain.ChainStatus;
                        chainCerts = [.. chain.ChainElements.Select(e => X509CertificateLoader.LoadCertificate(e.Certificate.RawDataMemory.Span))];
                    }
                    return true;
                },
#pragma warning restore CA5359
            };
            await ssl.AuthenticateAsClientAsync(options, cts.Token).ConfigureAwait(false);
            if (chainCerts.Count == 0 && ssl.RemoteCertificate is { } remote) chainCerts = [X509CertificateLoader.LoadCertificate(remote.GetRawCertData())];

            var fields = new List<KeyValuePair<string, string>>();
            var alpn = ssl.NegotiatedApplicationProtocol == default ? "none" : ssl.NegotiatedApplicationProtocol.ToString();
            var valid = errors == SslPolicyErrors.None;
            var expiry = chainCerts.Count > 0 ? (int)Math.Floor((chainCerts[0].NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays) : (int?)null;
            fields.Add(new("Host", $"{host}:{port}"));
            fields.Add(new("Protocol", ssl.SslProtocol.ToString()));
            fields.Add(new("Cipher suite", ssl.NegotiatedCipherSuite.ToString()));
            fields.Add(new("ALPN", alpn));
            fields.Add(new("Validation", valid ? "valid" : errors.ToString()));
            if (chainStatus.Length > 0) fields.Add(new("Chain status", Statuses(chainStatus)));
            if (expiry is { } d) fields.Add(new("Days until expiry", d.ToString(Inv)));
            var sb = new StringBuilder();
            sb.Append("Connected to ").Append(host).Append(':').Append(port).Append('\n')
              .Append("Protocol: ").Append(ssl.SslProtocol).Append('\n')
              .Append("Cipher suite: ").Append(ssl.NegotiatedCipherSuite).Append('\n')
              .Append("ALPN: ").Append(alpn).Append('\n')
              .Append("Validation: ").Append(valid ? "valid" : errors.ToString()).Append('\n');
            if (chainStatus.Length > 0) sb.Append("Chain status: ").Append(Statuses(chainStatus)).Append('\n');
            if (expiry is { } days) sb.Append("Days until expiry: ").Append(days).Append('\n');
            for (var i = 0; i < chainCerts.Count; i++)
            {
                sb.Append('\n');
                Describe(chainCerts[i], $"[{i}] ", fields, sb);
            }
            return new(sb.ToString(), fields);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolResult.Fail($"Timed out after {TlsTimeout.TotalSeconds:0} s connecting to {host}:{port}.");
        }
        catch (Exception e) when (e is SocketException or AuthenticationException or IOException)
        {
            return ToolResult.Fail($"{host}:{port}: {e.Message}");
        }
        finally
        {
            foreach (var c in chainCerts) c.Dispose();
        }
    }
}
