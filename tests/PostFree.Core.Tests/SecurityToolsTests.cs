using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Tools;

namespace PostFree.Core.Tests;

public class SecurityToolsTests
{
    static DevTool T(string id) => SecurityTools.All.Single(t => t.Id == id);

    static async Task<ToolResult> Run(string id, string input, params (string Key, string Value)[] options)
    {
        var result = await T(id).Run(input, new ToolArgs(options.ToDictionary(o => o.Key, o => o.Value)), TestContext.Current.CancellationToken);
        Assert.True(result.Error is null, result.Error);
        return result;
    }

    static string Field(ToolResult r, string key) => r.Fields!.Single(f => f.Key == key).Value;

    [Fact]
    public void Ids_are_unique_kebab_case_and_in_the_security_category()
    {
        Assert.Equal(SecurityTools.All.Count, SecurityTools.All.Select(t => t.Id).Distinct().Count());
        Assert.All(SecurityTools.All, t => Assert.Matches("^sec-[a-z0-9-]+$", t.Id));
        Assert.All(SecurityTools.All, t => Assert.Equal("Security", t.Category));
    }

    [Theory]
    [InlineData(59, "94287082", "46119246", "90693936")]
    [InlineData(1111111109, "07081804", "68084774", "25091201")]
    [InlineData(1111111111, "14050471", "67062674", "99943326")]
    [InlineData(1234567890, "89005924", "91819424", "93441116")]
    [InlineData(2000000000, "69279037", "90698825", "38618901")]
    [InlineData(20000000000, "65353130", "77737706", "47863826")]
    public void Totp_matches_rfc6238_vectors(long time, string sha1, string sha256, string sha512)
    {
        Assert.Equal(sha1, Otp.Totp(Encoding.ASCII.GetBytes("12345678901234567890"), time, 30, 8, "SHA1"));
        Assert.Equal(sha256, Otp.Totp(Encoding.ASCII.GetBytes("12345678901234567890123456789012"), time, 30, 8, "SHA256"));
        Assert.Equal(sha512, Otp.Totp(Encoding.ASCII.GetBytes("1234567890123456789012345678901234567890123456789012345678901234"), time, 30, 8, "SHA512"));
    }

    [Fact]
    public void Hotp_matches_rfc4226_vectors_and_otpauth_uris_parse()
    {
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal(["755224", "287082", "359152", "969429", "338314"], Enumerable.Range(0, 5).Select(c => Otp.Hotp(key, c, 6, "SHA1")));

        // "12345678901234567890" in base32.
        var a = Otp.Parse("otpauth://totp/ACME%20Co:john@example.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&algorithm=SHA256&digits=8&period=60");
        Assert.Equal(key, a.Key);
        Assert.Equal(("ACME Co", "john@example.com", "SHA256", 8, 60, false), (a.Issuer, a.Account, a.Algorithm, a.Digits, a.Period, a.Hotp));

        var r = Otp.Tool("otpauth://totp/x?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&digits=8", ToolArgs.Empty, DateTimeOffset.FromUnixTimeSeconds(59));
        Assert.Equal("94287082", Field(r, "Code"));
        Assert.Equal("1", Field(r, "Seconds left"));
        Assert.Equal(Otp.Totp(key, 89, 30, 8, "SHA1"), Field(r, "Next"));
        Assert.Throws<FormatException>(() => Otp.Base32("not base32!"));
    }

    [Fact]
    public void Totp_dynamic_variable_gives_the_current_code_and_leaves_bad_secrets_alone()
    {
        var vars = new VariableContext();
        var key = Otp.Base32("JBSWY3DPEHPK3PXP");
        var before = Otp.Totp(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 30, 6, "SHA1");
        var code = vars.Resolve("{{$totp JBSWY3DPEHPK3PXP}}");
        var after = Otp.Totp(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 30, 6, "SHA1");
        Assert.Contains(code, new[] { before, after });
        Assert.Equal("{{$totp not-base32!}}", vars.Resolve("{{$totp not-base32!}}"));
        Assert.NotNull(FakeData.Find("$totp"));
    }

    [Fact]
    public async Task Pkce_matches_rfc7636_and_generates_valid_pairs()
    {
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", SecurityTools.PkceChallenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk", "S256"));
        var r = await Run("sec-pkce", "", ("length", "43"));
        var verifier = Field(r, "code_verifier");
        Assert.Matches("^[A-Za-z0-9._~-]{43}$", verifier);
        Assert.Equal(SecurityTools.PkceChallenge(verifier, "S256"), Field(r, "code_challenge"));
        Assert.NotNull((await T("sec-pkce").Run("", new ToolArgs(new Dictionary<string, string> { ["length"] = "20" }), TestContext.Current.CancellationToken)).Error);
    }

    [Fact]
    public void Scrypt_matches_rfc7914_vectors()
    {
        Assert.Equal("77d6576238657b203b19ca42c18a0497f16b4844e3074ae8dfdffa3fede21442fcd0069ded0948f8326a753a0fc81f17e8d3e0fb2e0d3628cf35e20c38d18906",
            Convert.ToHexStringLower(PasswordHashing.ScryptRaw([], [], 16, 1, 1, 64)));
        Assert.Equal("fdbabe1c9d3472007856e7190d01e9fe7c6ad7cbc8237830e77376634b3731622eaf30d92e22a3886ff109279d9830dac727afb94a83ee6d8360cbdfa2cc0640",
            Convert.ToHexStringLower(PasswordHashing.ScryptRaw("password"u8.ToArray(), "NaCl"u8.ToArray(), 1024, 8, 16, 64)));
        var phc = PasswordHashing.Scrypt("pw", 1024, 8, 1);
        Assert.StartsWith("$scrypt$ln=10,r=8,p=1$", phc);
        Assert.True(PasswordHashing.Verify("pw", phc, out _));
        Assert.False(PasswordHashing.Verify("PW", phc, out _));
        Assert.Throws<ArgumentException>(() => PasswordHashing.ScryptRaw([], [], 1 << 24, 8, 1, 32)); // 16 GiB: refused, not attempted
    }

    [Fact]
    public void Bcrypt_verifies_a_known_hash_and_round_trips()
    {
        Assert.True(PasswordHashing.Verify("U*U", "$2a$05$CCCCCCCCCCCCCCCCCCCCC.E5YPO9kmyuRGyh0XouQYb4YMJKvyOeW", out var format));
        Assert.Equal("bcrypt $2a$", format);
        Assert.False(PasswordHashing.Verify("U*U*", "$2a$05$CCCCCCCCCCCCCCCCCCCCC.E5YPO9kmyuRGyh0XouQYb4YMJKvyOeW", out _));
        var hash = PasswordHashing.Bcrypt("secret", 4);
        Assert.StartsWith("$2b$04$", hash);
        Assert.True(PasswordHashing.Verify("secret", hash, out _));
        Assert.Throws<ArgumentException>(() => PasswordHashing.Bcrypt("x", 20));
    }

    [Fact]
    public void Argon2_and_pbkdf2_phc_strings_round_trip()
    {
        var argon = PasswordHashing.Argon2id("correct horse", 1024, 1, 1);
        Assert.StartsWith("$argon2id$v=19$m=1024,t=1,p=1$", argon);
        Assert.True(PasswordHashing.Verify("correct horse", argon, out var format));
        Assert.Equal("argon2id (PHC)", format);
        Assert.False(PasswordHashing.Verify("wrong", argon, out _));
        // The reference implementation's README example.
        Assert.True(PasswordHashing.Verify("password", "$argon2i$v=19$m=65536,t=2,p=4$c29tZXNhbHQ$RdescudvJCsgt3ub+b+dWRWJTmaaJObG", out _));

        var pbkdf2 = PasswordHashing.Pbkdf2("pw", 1000);
        Assert.StartsWith("$pbkdf2-sha256$i=1000$", pbkdf2);
        Assert.True(PasswordHashing.Verify("pw", pbkdf2, out _));
        Assert.False(PasswordHashing.Verify("pw2", pbkdf2, out _));
        Assert.Throws<FormatException>(() => PasswordHashing.Verify("pw", "plain text", out _));
    }

    [Fact]
    public async Task Password_hash_tool_hashes_verifies_and_reports_caps()
    {
        var hash = (await Run("sec-password-hash", "pw", ("algorithm", "bcrypt"), ("bcryptCost", "4"))).Output;
        Assert.Equal("Match", Field(await Run("sec-password-hash", "pw", ("verify", hash)), "Result"));
        Assert.Equal("No match", Field(await Run("sec-password-hash", "nope", ("verify", hash)), "Result"));
        var capped = await T("sec-password-hash").Run("pw", new ToolArgs(new Dictionary<string, string> { ["algorithm"] = "Argon2id", ["argonMemory"] = "99999999" }), TestContext.Current.CancellationToken);
        Assert.Contains("1 GiB", capped.Error);
    }

    [Fact]
    public async Task Generated_certificate_inspects_back()
    {
        var generated = await Run("sec-cert-generate", "", ("cn", "test.local"), ("sans", "test.local, 127.0.0.1, ops@test.local"), ("days", "30"));
        Assert.Contains("-----BEGIN PRIVATE KEY-----", generated.Output);
        var r = await Run("sec-cert-inspect", generated.Output);
        Assert.Equal("CN=test.local", Field(r, "Subject"));
        Assert.Equal("DNS:test.local, IP:127.0.0.1, email:ops@test.local", Field(r, "SANs"));
        Assert.Equal("EC P-256", Field(r, "Public key"));
        Assert.Equal("yes", Field(r, "Self-signed"));
        Assert.Equal("no", Field(r, "Expired"));
        Assert.InRange(int.Parse(Field(r, "Days left"), System.Globalization.CultureInfo.InvariantCulture), 29, 30);
        Assert.Equal("not a CA", Field(r, "Basic constraints"));
        Assert.Equal(95, Field(r, "SHA-256 fingerprint").Length);
        Assert.StartsWith("valid", Field(r, "Chain"));
        Assert.Contains("X509v3 extensions:", r.Output);
    }

    [Fact]
    public async Task Pasted_chain_validates_against_its_own_root()
    {
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var now = DateTimeOffset.UtcNow;
        using var ca = Certificates.Request("Test Root", "", caKey, isCa: true).CreateSelfSigned(now.AddDays(-1), now.AddDays(10));
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var leaf = Certificates.Request("api.test", "api.test", leafKey, isCa: false).Create(ca, now.AddHours(-1), now.AddDays(5), [1, 2, 3]);
        // Root first: the inspector still finds the leaf.
        var r = await Run("sec-cert-inspect", ca.ExportCertificatePem() + "\n" + leaf.ExportCertificatePem());
        Assert.StartsWith("valid (2 elements, trusting the pasted root)", Field(r, "Chain"));
        Assert.Equal("CN=api.test", Field(r, "[0] Subject"));
        Assert.Equal("CN=Test Root", Field(r, "[1] Subject"));
        Assert.Equal("CA", Field(r, "[1] Basic constraints"));
        Assert.Equal("no", Field(r, "[0] Self-signed"));
        Assert.Equal("01:02:03", Field(r, "[0] Serial"));
    }

    [Theory]
    [InlineData("RSA 2048")]
    [InlineData("ECDSA P-384")]
    public async Task Keys_round_trip_between_pem_and_jwk(string keyType)
    {
        var generated = await Run("sec-cert-generate", "", ("key", keyType));
        var keyPem = generated.Output[..(generated.Output.IndexOf("-----END PRIVATE KEY-----", StringComparison.Ordinal) + 25)];

        var jwk = await Run("sec-key-convert", keyPem, ("to", KeyFormats.ToJwk));
        Assert.Contains("\"d\"", jwk.Output);
        var back = await Run("sec-key-convert", jwk.Output, ("to", KeyFormats.ToPem));
        using (var a = KeyFormats.Load(keyPem, null)[0])
        using (var b = KeyFormats.Load(back.Output, null)[0])
            Assert.Equal(a.Key.ExportPkcs8PrivateKey(), b.Key.ExportPkcs8PrivateKey());

        // PKCS#1/SEC1 and DER round-trip too, and the kid (RFC 7638) is the same for the public half.
        var legacy = await Run("sec-key-convert", keyPem, ("to", KeyFormats.ToPemLegacy));
        Assert.Contains(keyType.StartsWith("RSA", StringComparison.Ordinal) ? "BEGIN RSA PRIVATE KEY" : "BEGIN EC PRIVATE KEY", legacy.Output);
        var der = await Run("sec-key-convert", legacy.Output, ("to", KeyFormats.ToDer), ("public", "true"));
        var jwks = await Run("sec-key-convert", der.Output, ("to", KeyFormats.ToJwks));
        Assert.StartsWith("{\n  \"keys\": [", jwks.Output);
        Assert.DoesNotContain("\"d\"", jwks.Output);
        Assert.Equal(Field(jwk, "Thumbprint (kid)"), Field(jwks, "Thumbprint (kid)"));
        Assert.Contains($"\"kid\": \"{Field(jwk, "Thumbprint (kid)")}\"", jwks.Output);
    }

    [Fact]
    public void Jwk_thumbprint_matches_rfc7638_example()
    {
        const string jwk = """
            {"kty":"RSA","n":"0vx7agoebGcQSuuPiLJXZptN9nndrQmbXEps2aiAFbWhM78LhWx4cbbfAAtVT86zwu1RK7aPFFxuhDR1L6tSoc_BJECPebWKRXjBZCiFV4n3oknjhMstn64tZ_2W-5JsGY4Hc5n9yBXArwl93lqt7_RN5w6Cf0h4QyQ5v-65YGjQR0_FDW2QvzqY368QQMicAtaSqzs8KJZgnYb9c7d0zgdAZHzu6qMQvRL5hajrn1n91CbOpbISD08qNLyrdkt-bFTWhAI4vMQFh6WeZu0fM4lFd2NcRwr3XPksINHaQ-G_xBniIqbw0Ls1jF44-csFCur-kEgU8awapJzKnqDKgw","e":"AQAB","alg":"RS256","kid":"2011-04-29"}
            """;
        using var key = KeyFormats.Load(jwk, null)[0];
        Assert.False(key.Private);
        Assert.Equal("NzbLsXh8uDCcd-6MNwXF4W_7noWXFZAfHkxZsRGC9Xs", KeyFormats.Thumbprint(key.Key));
    }

    [Fact]
    public async Task Pkcs12_bundle_inspects_with_its_password()
    {
        var generated = await Run("sec-cert-generate", "", ("cn", "bundle"));
        var p12 = await Run("sec-key-convert", generated.Output, ("to", KeyFormats.ToPkcs12), ("password", "s3cret"));
        var r = await Run("sec-cert-inspect", p12.Output, ("password", "s3cret"));
        Assert.Equal("CN=bundle", Field(r, "Subject"));
        Assert.Equal("included", Field(r, "Private key"));
        Assert.NotNull((await T("sec-cert-inspect").Run(p12.Output, new ToolArgs(new Dictionary<string, string> { ["password"] = "wrong" }), TestContext.Current.CancellationToken)).Error);
    }

    [Fact]
    public async Task Csr_generates_and_decodes()
    {
        var csr = await Run("sec-csr-generate", "", ("cn", "CN=svc, O=Acme"), ("sans", "svc.acme.test"), ("key", "RSA 2048"));
        Assert.Contains("-----BEGIN CERTIFICATE REQUEST-----", csr.Output);
        Assert.True(T("sec-csr-inspect").Detect!(csr.Output));
        var r = await Run("sec-csr-inspect", csr.Output);
        Assert.Equal("CN=svc, O=Acme", Field(r, "Subject"));
        Assert.Equal("RSA 2048 bit", Field(r, "Public key"));
        Assert.Equal("DNS:svc.acme.test", Field(r, "SANs"));
        Assert.Equal("valid", Field(r, "Signature"));
    }

    [Fact]
    public void Detect_recognizes_each_tools_input()
    {
        bool D(string id, string s) => T(id).Detect?.Invoke(s) ?? false;
        Assert.True(D("sec-cert-inspect", "subject=CN=x\n-----BEGIN CERTIFICATE-----\nMII...\n-----END CERTIFICATE-----"));
        Assert.False(D("sec-cert-inspect", "-----BEGIN CERTIFICATE REQUEST-----"));
        Assert.True(D("sec-csr-inspect", "-----BEGIN CERTIFICATE REQUEST-----"));
        Assert.True(D("sec-key-convert", "-----BEGIN PRIVATE KEY-----\n"));
        Assert.True(D("sec-key-convert", "-----BEGIN EC PRIVATE KEY-----\n"));
        Assert.True(D("sec-key-convert", "-----BEGIN PUBLIC KEY-----\n"));
        Assert.True(D("sec-key-convert", """ {"kty":"EC","crv":"P-256"} """));
        Assert.False(D("sec-key-convert", """{"name":"kty"}"""));
        Assert.True(D("sec-totp", "  otpauth://totp/x?secret=ABC"));
        Assert.False(D("sec-totp", "https://example.com"));
        Assert.Null(T("sec-tls-inspect").Detect);
    }

    [Fact]
    public async Task Tls_inspector_reports_a_local_server_without_failing_on_its_untrusted_certificate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = Certificates.Request("localhost", "localhost", key, isCa: false).CreateSelfSigned(now.AddDays(-1), now.AddDays(20));
        // Windows' TLS stack needs a key it can reach outside this process: round-trip through PKCS#12.
        using var cert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                using var ssl = new SslStream(client.GetStream());
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                }, ct);
                _ = await ssl.ReadAsync(new byte[1], ct); // until the client hangs up
            }, ct);

            var r = await Run("sec-tls-inspect", $"localhost:{port}");
            Assert.Equal("http/1.1", Field(r, "ALPN"));
            Assert.Contains("RemoteCertificateChainErrors", Field(r, "Validation"));
            Assert.Equal("CN=localhost", Field(r, "[0] Subject"));
            Assert.InRange(int.Parse(Field(r, "Days until expiry"), System.Globalization.CultureInfo.InvariantCulture), 19, 20);
            Assert.StartsWith("Tls", Field(r, "Protocol"));
            try { await server.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch (IOException) { } // the client hung up mid-read
        }
        finally
        {
            listener.Stop();
        }

        var refused = await T("sec-tls-inspect").Run("not a host", ToolArgs.Empty, ct);
        Assert.NotNull(refused.Error);
    }
}
