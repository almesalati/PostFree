using System.Security.Cryptography;
using System.Text;
using PostFree.Core.Tools;

namespace PostFree.Core.Tests;

public sealed class DevToolsTests
{
    static byte[] Hex(string s) => Bytes.Parse(s, ByteFormat.Hex);
    static string Hex(byte[] b) => Bytes.Format(b, ByteFormat.Hex);
    static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    // Real CryptoJS 4.2 output: CryptoJS.AES.encrypt("Hello from CryptoJS", "secret passphrase").
    const string CryptoJsCiphertext = "U2FsdGVkX1+3NnLE61AVXTYvkbWaiYz2FrQDGJjmrcm1w5WzMHZUSXDknjcLD4Ap";

    [Fact]
    public void Bytes_parse_leniently_and_format()
    {
        Assert.Equal([0xde, 0xad, 0xbe, 0xef], Bytes.Parse("0xDE:AD be\nef", ByteFormat.Hex));
        Assert.Equal([0xfb, 0xff], Bytes.Parse("-_8", ByteFormat.Base64Url));
        Assert.Equal([0xfb, 0xff], Bytes.Parse(" +/8 ", ByteFormat.Base64)); // missing padding
        Assert.Equal("-_8", Bytes.Format([0xfb, 0xff], ByteFormat.Base64Url));
        Assert.Equal("+/8=", Bytes.Format([0xfb, 0xff], ByteFormat.Base64));
        Assert.Equal("é", Bytes.Format([0xc3, 0xa9], ByteFormat.Utf8));
        Assert.Contains("even", Assert.Throws<FormatException>(() => Bytes.Parse("abc", ByteFormat.Hex)).Message);
        Assert.Throws<FormatException>(() => Bytes.Parse("zz", ByteFormat.Hex));
        Assert.Throws<FormatException>(() => Bytes.Parse("a$b=", ByteFormat.Base64));
    }

    [Theory]
    [InlineData(TextCodec.Base64, "héllo wörld", "aMOpbGxvIHfDtnJsZA==")]
    [InlineData(TextCodec.Base64Url, "??>", "Pz8-")]
    [InlineData(TextCodec.Url, "a b&c=d/é", "a+b%26c%3Dd%2F%C3%A9")]
    [InlineData(TextCodec.UrlComponent, "a b&c", "a%20b%26c")]
    [InlineData(TextCodec.Html, "<a href=\"x\">&</a>", "&lt;a href=&quot;x&quot;&gt;&amp;&lt;/a&gt;")]
    [InlineData(TextCodec.Hex, "hi", "6869")]
    [InlineData(TextCodec.JsonString, "say \"hi\"\n\té", "say \\\"hi\\\"\\n\\té")]
    [InlineData(TextCodec.UnicodeEscape, "café ☕", "caf\\u00e9 \\u2615")]
    public void Codecs_round_trip(TextCodec codec, string text, string encoded)
    {
        Assert.Equal(encoded, Codecs.Encode(codec, text));
        Assert.Equal(text, Codecs.Decode(codec, encoded));
    }

    [Fact]
    public void Codecs_decode_variants_and_report_bad_input()
    {
        Assert.Equal("a\nb", Codecs.Decode(TextCodec.JsonString, "\"a\\nb\"")); // quotes optional
        Assert.Equal("\\x \\u12", Codecs.Decode(TextCodec.UnicodeEscape, "\\x \\u12")); // not escapes: kept
        Assert.Throws<FormatException>(() => Codecs.Decode(TextCodec.JsonString, "bad \\q escape"));
    }

    [Fact]
    public void Digests_match_known_answers()
    {
        Assert.Equal("5d41402abc4b2a76b9719d911017c592", Hex(Digests.Hash(DigestKind.Md5, Utf8("hello"))));
        Assert.Equal("a9993e364706816aba3e25717850c26c9cd0d89d", Hex(Digests.Hash(DigestKind.Sha1, Utf8("abc"))));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Hex(Digests.Hash(DigestKind.Sha256, Utf8("abc"))));
        // RFC 4231 test cases 1 and 2.
        Assert.Equal("b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7",
            Hex(Digests.Hmac(DigestKind.Sha256, Hex("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b"), Utf8("Hi There"))));
        Assert.Equal("5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843",
            Hex(Digests.Hmac(DigestKind.Sha256, Utf8("Jefe"), Utf8("what do ya want for nothing?"))));
        Assert.Equal("164b7a7bfcf819e2e395fbe73b56e0a387bd64222e831fd610270cd7ea2505549758bf75c05a994a6d034f65f8f0e6fdcaeab1a34d4a6b4b636e070a38bce737",
            Hex(Digests.Hmac(DigestKind.Sha512, Utf8("Jefe"), Utf8("what do ya want for nothing?"))));
        if (Digests.IsSupported(DigestKind.Sha3_256))
            Assert.Equal("3a985da74fe225b2045c172d6bd390bd855f086e3e9d525b46bfe24511431532", Hex(Digests.Hash(DigestKind.Sha3_256, Utf8("abc"))));
        else
            Assert.Throws<PlatformNotSupportedException>(() => Digests.Hash(DigestKind.Sha3_256, Utf8("abc")));
    }

    [Fact]
    public void Aes_gcm_matches_the_gcm_spec_vectors_and_rejects_tampering()
    {
        // GCM spec (McGrew & Viega) test case 2: zero key, nonce and block.
        Assert.Equal("000000000000000000000000" + "0388dace60b6a392f328c2b971b2fe78" + "ab6e47d42cec13bdf53a67b21257bddf",
            Hex(Ciphers.AesGcmEncrypt(new byte[16], new byte[16], new byte[12])));
        // Test case 4: with AAD.
        var key = Hex("feffe9928665731c6d6a8f9467308308");
        var iv = Hex("cafebabefacedbaddecaf888");
        var p = Hex("d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b39");
        var aad = Hex("feedfacedeadbeeffeedfacedeadbeefabaddad2");
        var sealedData = Ciphers.AesGcmEncrypt(key, p, iv, aad);
        Assert.Equal("cafebabefacedbaddecaf888"
            + "42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091"
            + "5bc94fbc3221a5db94fae95ae7121a47", Hex(sealedData));
        Assert.Equal(p, Ciphers.AesGcmDecrypt(key, sealedData, aad));
        Assert.ThrowsAny<CryptographicException>(() => Ciphers.AesGcmDecrypt(key, sealedData)); // AAD missing
        sealedData[20] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => Ciphers.AesGcmDecrypt(key, sealedData, aad));

        var random = Ciphers.AesGcmEncrypt(key, Utf8("hi"));
        Assert.Equal("hi", Encoding.UTF8.GetString(Ciphers.AesGcmDecrypt(key, random)));
        if (Ciphers.ChaCha20Poly1305Supported)
            Assert.Equal("hi", Encoding.UTF8.GetString(Ciphers.ChaCha20Poly1305Decrypt(new byte[32], Ciphers.ChaCha20Poly1305Encrypt(new byte[32], Utf8("hi")))));
    }

    [Fact]
    public void Aes_modes_match_CryptoJS_and_round_trip_with_a_random_iv()
    {
        var key = Hex("000102030405060708090a0b0c0d0e0f");
        var iv = Hex("0f0e0d0c0b0a09080706050403020100");
        var text = Utf8("key mode text");
        // CryptoJS.AES.encrypt("key mode text", key, { iv, mode, padding }) output.
        Assert.Equal("MdcQPXZql6b5JZZ4WMxgew==", Convert.ToBase64String(Ciphers.AesEncrypt(AesMode.Cbc, key, text, iv)));
        Assert.Equal("hEk5iHin7KVbcGmFlPDSjg==", Convert.ToBase64String(Ciphers.AesEncrypt(AesMode.Ecb, key, text)));
        Assert.Equal("S8yAstkjP40ka5mkGK2aaQ==", Convert.ToBase64String(Ciphers.AesEncrypt(AesMode.Ctr, key, text, iv)));
        Assert.Equal("S8yAstkjP40ka5mkGA==", Convert.ToBase64String(Ciphers.AesEncrypt(AesMode.Ctr, key, text, iv, padding: false)));
        Assert.Equal(text, Ciphers.AesDecrypt(AesMode.Ctr, key, Convert.FromBase64String("S8yAstkjP40ka5mkGK2aaQ=="), iv));

        foreach (var mode in new[] { AesMode.Cbc, AesMode.Ctr })
        {
            var withIv = Ciphers.AesEncrypt(mode, key, text);
            Assert.Equal(32, withIv.Length); // IV + one block
            Assert.Equal(text, Ciphers.AesDecrypt(mode, key, withIv));
        }
        Assert.Contains("16, 24 or 32", Assert.Throws<ArgumentException>(() => Ciphers.AesEncrypt(AesMode.Cbc, new byte[5], text, iv)).Message);
    }

    [Fact]
    public void Passphrase_mode_reads_CryptoJS_output_and_reproduces_it()
    {
        var data = Convert.FromBase64String(CryptoJsCiphertext);
        Assert.Equal("Hello from CryptoJS", Encoding.UTF8.GetString(Ciphers.PassphraseDecrypt("secret passphrase", data)));
        var (key, iv) = Ciphers.EvpBytesToKey(Utf8("secret passphrase"), data.AsSpan(8, 8));
        Assert.Equal("4c138d450a3a99914c5747883b8c51fad166bde7c628ed332afc02fe87735d3d", Hex(key));
        Assert.Equal("7fbef77e36151e254990ada676daa7c2", Hex(iv));
        Assert.Equal(CryptoJsCiphertext, Convert.ToBase64String(Ciphers.PassphraseEncrypt("secret passphrase", Utf8("Hello from CryptoJS"), Hex("b73672c4eb50155d"))));
        Assert.Contains("Wrong passphrase", Assert.Throws<CryptographicException>(() => Ciphers.PassphraseDecrypt("nope", data)).Message);
        Assert.Throws<CryptographicException>(() => Ciphers.PassphraseDecrypt("x", Utf8("plain")));
    }

    [Fact]
    public void Pbkdf2_matches_known_answers()
    {
        // RFC 6070 (SHA-1) and the common PBKDF2-HMAC-SHA256 vector.
        Assert.Equal("4b007901b765489abead49d926f721d065a429c1", Hex(Ciphers.Pbkdf2(Utf8("password"), Utf8("salt"), 4096, 20, DigestKind.Sha1)));
        Assert.Equal("632c2812e46d4604102ba7618e9d6d7d2f8128f6266b4a03264d2a0460b7dcb3", Hex(Ciphers.Pbkdf2(Utf8("password"), Utf8("salt"), 1000, 32)));
        Assert.Throws<ArgumentException>(() => Ciphers.Pbkdf2(Utf8("p"), Utf8("s"), 1, 16, DigestKind.Md5));
        Assert.Throws<ArgumentException>(() => Ciphers.Pbkdf2(Utf8("p"), Utf8("s"), Ciphers.MaxPbkdf2Iterations + 1, 16));
    }

    [Fact]
    public void Rsa_and_ecdsa_round_trip_with_pem_keys()
    {
        var (priv, pub) = RsaTools.Generate();
        Assert.StartsWith("-----BEGIN PRIVATE KEY-----", priv);
        Assert.StartsWith("-----BEGIN PUBLIC KEY-----", pub);
        foreach (var padding in Enum.GetValues<RsaPadding>())
            Assert.Equal("secret", Encoding.UTF8.GetString(RsaTools.Decrypt(priv, RsaTools.Encrypt(pub, Utf8("secret"), padding), padding)));
        foreach (var pss in new[] { false, true })
        {
            var sig = RsaTools.Sign(priv, Utf8("msg"), DigestKind.Sha384, pss);
            Assert.True(RsaTools.Verify(pub, Utf8("msg"), sig, DigestKind.Sha384, pss));
            Assert.False(RsaTools.Verify(pub, Utf8("msh"), sig, DigestKind.Sha384, pss));
        }
        using (var rsa = RSA.Create()) // PKCS#1 PEM works as well
        {
            rsa.ImportFromPem(priv);
            Assert.True(RsaTools.Verify(rsa.ExportRSAPublicKeyPem(), Utf8("m"), RsaTools.Sign(rsa.ExportRSAPrivateKeyPem(), Utf8("m"))));
        }

        foreach (var (curve, size) in new[] { (EcCurve.P256, 64), (EcCurve.P384, 96), (EcCurve.P521, 132) })
        {
            var (ecPriv, ecPub) = RsaTools.GenerateEc(curve);
            var sig = RsaTools.SignEc(ecPriv, Utf8("msg"));
            Assert.Equal(size, sig.Length); // r|s
            Assert.True(RsaTools.VerifyEc(ecPub, Utf8("msg"), sig));
            Assert.True(RsaTools.VerifyEc(ecPub, Utf8("msg"), RsaTools.SignEc(ecPriv, Utf8("msg"), der: true), der: true));
        }
        Assert.Contains("PEM", Assert.Throws<ArgumentException>(() => RsaTools.Encrypt("not a key", Utf8("x"))).Message);
    }

    [Fact]
    public void Jwt_decodes_verifies_and_signs_the_jwt_io_token()
    {
        const string token = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIiwibmFtZSI6IkpvaG4gRG9lIiwiaWF0IjoxNTE2MjM5MDIyfQ.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
        var info = JwtTools.Decode(token);
        Assert.Equal("HS256", info.Algorithm);
        Assert.Contains("\"name\": \"John Doe\"", info.PayloadJson);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1516239022), info.IssuedAt);
        Assert.Null(info.Expires);
        Assert.False(info.IsExpired);
        Assert.Equal(JwtVerification.Valid, JwtTools.Verify(token, "your-256-bit-secret"));
        Assert.Equal(JwtVerification.Invalid, JwtTools.Verify(token, "wrong"));
        Assert.Equal(token, JwtTools.Sign("HS256", "", """{"sub":"1234567890","name":"John Doe","iat":1516239022}""", "your-256-bit-secret"));

        var unsigned = JwtTools.Sign("none", null, """{"exp":1}""", "");
        Assert.EndsWith(".", unsigned);
        Assert.Equal(JwtVerification.Unsigned, JwtTools.Verify(unsigned, ""));
        Assert.True(JwtTools.Decode(unsigned).IsExpired);

        var (priv, pub) = RsaTools.Generate();
        var (ecPriv, ecPub) = RsaTools.GenerateEc();
        foreach (var (alg, sk, vk) in new[] { ("RS256", priv, pub), ("PS512", priv, pub), ("ES256", ecPriv, ecPub) })
        {
            var t = JwtTools.Sign(alg, """{"kid":"k1"}""", """{"a":1}""", sk);
            Assert.Contains("\"kid\": \"k1\"", JwtTools.Decode(t).HeaderJson);
            Assert.Equal(JwtVerification.Valid, JwtTools.Verify(t, vk));
        }
        Assert.Throws<FormatException>(() => JwtTools.Decode("a.b"));
        Assert.Throws<ArgumentException>(() => JwtTools.Sign("HS999", null, "{}", "k"));
    }

    [Fact]
    public void Ids_have_the_right_shapes()
    {
        Assert.Equal('4', Ids.UuidV4()[14]);
        Assert.Equal('7', Ids.UuidV7()[14]);
        var ulid = Ids.Ulid(DateTimeOffset.FromUnixTimeMilliseconds(1469918176385));
        Assert.Equal(26, ulid.Length);
        Assert.StartsWith("01ARYZ6S41", ulid); // the ULID spec's timestamp example
        Assert.Matches("^[A-Za-z0-9_-]{21}$", Ids.NanoId());
        Assert.Equal(32, Bytes.Parse(Ids.RandomBytes(32, ByteFormat.Base64), ByteFormat.Base64).Length);
        var pw = Ids.Password(4, symbols: false, digits: true);
        Assert.Contains(pw, char.IsDigit);
        Assert.Contains(pw, char.IsUpper);
        Assert.Contains(pw, char.IsLower);
        Assert.Throws<ArgumentException>(() => Ids.Password(2));
    }

    [Fact]
    public void Timestamps_parse_seconds_milliseconds_and_dates()
    {
        var now = DateTimeOffset.Parse("2024-05-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var s = Timestamps.Parse("1714554000", now); // 09:00 UTC
        Assert.Equal(1714554000000, s.UnixMilliseconds);
        Assert.Equal("2024-05-01T09:00:00.000Z", s.IsoUtc);
        Assert.Equal("Wed, 01 May 2024 09:00:00 GMT", s.Rfc1123);
        Assert.Equal("3 hours ago", s.Relative);
        Assert.Equal(1714554000, Timestamps.Parse("1714554000000", now).UnixSeconds);
        Assert.Equal(1714554000, Timestamps.Parse("Wed, 01 May 2024 09:00:00 GMT", now).UnixSeconds);
        Assert.Equal("in 2 days", Timestamps.Parse("2024-05-03T12:00:00+00:00", now).Relative);
        Assert.Equal(1714554000, Timestamps.Parse("2024-05-01T09:00:00", now).UnixSeconds); // no offset: UTC
        Assert.Throws<FormatException>(() => Timestamps.Parse("yesterday-ish", now));
    }
}
