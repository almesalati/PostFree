using System.Net;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Tools;

namespace PostFree.Core.Tests;

/// <summary>CryptoJS and pf.crypto in scripts. Expected values are real crypto-js 4.2 output or standard test vectors.</summary>
public sealed class ScriptCryptoTests
{
    const string JwtIo = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIiwibmFtZSI6IkpvaG4gRG9lIiwiaWF0IjoxNTE2MjM5MDIyfQ.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";

    /// <summary>Runs <paramref name="script"/> and returns its console lines.</summary>
    static string[] Run(string script, VariableContext? vars = null, bool strict = false)
    {
        var http = new HttpEngine(new CookieContainer(), new HttpClientHandler()) { ScriptOptions = new ScriptOptions { StrictMode = strict } };
        var ctx = new ScriptContext(vars ?? new VariableContext(), new RequestItem { Url = "http://api.test" });
        Assert.Null(new ScriptEngine(http).Run(script, ctx, TestContext.Current.CancellationToken));
        return [.. ctx.Console];
    }

    [Fact]
    public void CryptoJS_hmac_md5_and_hash_snippets_match_crypto_js()
    {
        Assert.Equal(
        [
            "W9zBRr9gdU5qBCQmCJV1x1oAPwidJzmDnexYuWTsOEM=",
            "5d41402abc4b2a76b9719d911017c592",
            "3a81oZNherrMQXNJriBBMRLm+k6JqX6iCp7u5ktV05ohkpkqJ0/BqDa6PCOj/uu9RU1EI2Q86A4qmslPpUyknw==",
            "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7",
        ], Run("""
            console.log(CryptoJS.HmacSHA256("what do ya want for nothing?", "Jefe").toString(CryptoJS.enc.Base64));
            console.log(CryptoJS.MD5("hello").toString());
            console.log(CryptoJS.SHA512("abc").toString(CryptoJS.enc.Base64));
            console.log(CryptoJS.HmacSHA256("Hi There", CryptoJS.enc.Hex.parse("0b".repeat(20))).toString(CryptoJS.enc.Hex));
            """));
    }

    [Fact]
    public void CryptoJS_AES_passphrase_decrypts_crypto_js_output_and_round_trips()
    {
        Assert.Equal(["Hello from CryptoJS", "true", "8 32 16", "secret", "U2FsdGVkX1+3NnLE61AVXTYvkbWaiYz2FrQDGJjmrcm1w5WzMHZUSXDknjcLD4Ap"], Run("""
            const bytes = CryptoJS.AES.decrypt("U2FsdGVkX1+3NnLE61AVXTYvkbWaiYz2FrQDGJjmrcm1w5WzMHZUSXDknjcLD4Ap", "secret passphrase");
            console.log(bytes.toString(CryptoJS.enc.Utf8));
            const ct = CryptoJS.AES.encrypt("secret", "pass");
            console.log(String(ct.toString().startsWith("U2FsdGVkX1")));
            console.log(ct.salt.sigBytes, ct.key.sigBytes, ct.iv.sigBytes);
            console.log(CryptoJS.AES.decrypt(ct, "pass").toString(CryptoJS.enc.Utf8));
            console.log(CryptoJS.AES.encrypt("Hello from CryptoJS", "secret passphrase", { salt: CryptoJS.enc.Hex.parse("b73672c4eb50155d") }).toString());
            """));
    }

    [Fact]
    public void CryptoJS_AES_with_a_key_matches_crypto_js_modes()
    {
        Assert.Equal(["MdcQPXZql6b5JZZ4WMxgew==", "hEk5iHin7KVbcGmFlPDSjg==", "S8yAstkjP40ka5mkGK2aaQ==", "S8yAstkjP40ka5mkGA==", "key mode text", "key mode text"], Run("""
            const key = CryptoJS.enc.Hex.parse("000102030405060708090a0b0c0d0e0f"), iv = CryptoJS.enc.Hex.parse("0f0e0d0c0b0a09080706050403020100");
            console.log(CryptoJS.AES.encrypt("key mode text", key, { iv }).toString());
            console.log(CryptoJS.AES.encrypt("key mode text", key, { mode: CryptoJS.mode.ECB }).toString());
            console.log(CryptoJS.AES.encrypt("key mode text", key, { iv, mode: CryptoJS.mode.CTR }).toString());
            console.log(CryptoJS.AES.encrypt("key mode text", key, { iv, mode: CryptoJS.mode.CTR, padding: CryptoJS.pad.NoPadding }).toString());
            console.log(CryptoJS.AES.decrypt("MdcQPXZql6b5JZZ4WMxgew==", key, { iv }).toString(CryptoJS.enc.Utf8));
            const params = CryptoJS.lib.CipherParams.create({ ciphertext: CryptoJS.enc.Base64.parse("hEk5iHin7KVbcGmFlPDSjg==") });
            console.log(CryptoJS.AES.decrypt(params, key, { mode: CryptoJS.mode.ECB }).toString(CryptoJS.enc.Utf8));
            """));
    }

    [Fact]
    public void CryptoJS_encoders_word_arrays_and_PBKDF2_match_crypto_js()
    {
        Assert.Equal(["632c2812e46d4604102ba7618e9d6d7d2f8128f6266b4a03264d2a0460b7dcb3", "ae4d0c95af6b46d32d0adff928f06dd0", "-_8", "00680069", "é",
            "0102030405 5", "16", "aGk=", "hi", "true"], Run("""
            console.log(CryptoJS.PBKDF2("password", "salt", { keySize: 8, iterations: 1000, hasher: CryptoJS.algo.SHA256 }).toString());
            console.log(CryptoJS.PBKDF2("password", "salt", { iterations: 2 }).toString());
            console.log(CryptoJS.enc.Base64url.stringify(CryptoJS.enc.Hex.parse("fbff")));
            console.log(CryptoJS.enc.Hex.stringify(CryptoJS.enc.Utf16.parse("hi")));
            console.log(CryptoJS.enc.Latin1.stringify(CryptoJS.enc.Hex.parse("e9")));
            const wa = CryptoJS.enc.Hex.parse("010203").concat(CryptoJS.enc.Hex.parse("0405"));
            console.log(wa.toString(), wa.sigBytes);
            console.log(CryptoJS.lib.WordArray.random(16).sigBytes);
            console.log(CryptoJS.enc.Utf8.parse("hi").toString(CryptoJS.enc.Base64));
            console.log(CryptoJS.enc.Base64.parse("aGk=").toString(CryptoJS.enc.Utf8));
            console.log(String(require("crypto-js") === CryptoJS));
            """));
    }

    [Fact]
    public void CryptoJS_can_be_required_into_a_variable_in_sloppy_and_strict_mode()
    {
        Assert.Equal(["5d41402abc4b2a76b9719d911017c592"], Run("var CryptoJS = require('crypto-js'); console.log(CryptoJS.MD5('hello').toString());"));
        Assert.Equal(["5d41402abc4b2a76b9719d911017c592"], Run("const CryptoJS = require('crypto-js'); console.log(CryptoJS.MD5('hello').toString());", strict: true));
        Assert.Equal(["mine"], Run("CryptoJS = 'mine'; console.log(CryptoJS);", strict: true));
    }

    [Fact]
    public void Pm_crypto_hashes_encrypts_and_signs()
    {
        var (priv, pub) = RsaTools.Generate();
        var (ecPriv, ecPub) = RsaTools.GenerateEc();
        var vars = new VariableContext { Environment = { ["priv"] = priv, ["pub"] = pub, ["ecPriv"] = ecPriv, ["ecPub"] = ecPub } };
        Assert.Equal(
        [
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            "XUFAKrxLKna5cZ2REBfFkg==",
            "W9zBRr9gdU5qBCQmCJV1x1oAPwidJzmDnexYuWTsOEM=",
            "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843",
            "0000000000000000000000000388dace60b6a392f328c2b971b2fe78ab6e47d42cec13bdf53a67b21257bddf",
            "gcm text", "rsa text", "true false", "true",
            JwtIo, "John Doe HS256", "true false",
            "36 16",
        ], Run("""
            const c = pf.crypto, env = pf.environment;
            console.log(c.hash('sha256', 'abc'));
            console.log(c.hash('MD5', 'hello', 'base64'));
            console.log(c.hmac('sha256', 'Jefe', 'what do ya want for nothing?', 'base64'));
            console.log(c.hmac('sha256', { base64: btoa('Jefe') }, 'what do ya want for nothing?'));
            console.log(c.aesGcmEncrypt({ hex: '00'.repeat(16) }, { hex: '00'.repeat(16) }, { iv: { hex: '00'.repeat(12) }, enc: 'hex' }));
            const key = c.randomBytes(32), sealed = c.aesGcmEncrypt({ hex: key }, 'gcm text', { aad: 'ctx' });
            console.log(c.aesGcmDecrypt({ hex: key }, sealed, { aad: 'ctx' }));
            console.log(c.rsaDecrypt(env.get('priv'), c.rsaEncrypt(env.get('pub'), 'rsa text')));
            const sig = c.rsaSign(env.get('priv'), 'msg', { hash: 'sha512', pss: true });
            console.log(c.rsaVerify(env.get('pub'), 'msg', sig, { hash: 'sha512', pss: true }), c.rsaVerify(env.get('pub'), 'other', sig, { hash: 'sha512', pss: true }));
            console.log(c.ecVerify(env.get('ecPub'), 'msg', c.ecSign(env.get('ecPriv'), 'msg')));
            const token = c.jwt.sign({ sub: '1234567890', name: 'John Doe', iat: 1516239022 }, 'your-256-bit-secret');
            console.log(token);
            const d = c.jwt.decode(token);
            console.log(d.payload.name, d.header.alg);
            console.log(c.jwt.verify(token, 'your-256-bit-secret'), c.jwt.verify(token, 'nope'));
            console.log(c.uuid().length, c.randomBytes(8).length);
            """, vars));
    }

    [Fact]
    public void Crypto_errors_reach_the_script_with_readable_messages()
    {
        var http = new HttpEngine(new CookieContainer(), new HttpClientHandler());
        string? Err(string s) => new ScriptEngine(http).Run(s, new ScriptContext(new VariableContext(), new RequestItem()), TestContext.Current.CancellationToken);
        Assert.Contains("Unknown hash 'sha9'", Err("pf.crypto.hash('sha9', 'x')"));
        Assert.Contains("needs an iv", Err("CryptoJS.AES.encrypt('x', CryptoJS.enc.Hex.parse('00'.repeat(16)))"));
        Assert.Contains("wrong passphrase", Err("CryptoJS.AES.decrypt('U2FsdGVkX1+3NnLE61AVXTYvkbWaiYz2FrQDGJjmrcm1w5WzMHZUSXDknjcLD4Ap', 'wrong')"));
        Assert.Contains("PEM", Err("pf.crypto.rsaEncrypt('not a key', 'x')"));
    }
}
