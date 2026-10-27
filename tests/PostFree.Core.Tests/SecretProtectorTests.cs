using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PostFree.Core.Http;

namespace PostFree.Core.Tests;

public sealed class SecretProtectorTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-sec-" + Guid.NewGuid().ToString("N"));
    string StatePath => Path.Combine(_root, ".postfree", "state.json");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")] // skipped elsewhere
    public void Windows_uses_the_dpapi_format_older_builds_wrote()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("DPAPI is Windows-only");
        const string value = "s3cr3t-ünïcode";
        // Exactly what LocalState wrote before SecretProtector existed.
        var legacy = "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
        Assert.Equal(value, SecretProtector.Unprotect(legacy));

        var token = SecretProtector.Protect(value);
        Assert.StartsWith("dpapi:", token, StringComparison.Ordinal);
        Assert.Equal(value, Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(token["dpapi:".Length..]), null, DataProtectionScope.CurrentUser)));
        Assert.True(SecretProtector.IsProtected(token));
        Assert.Null(SecretProtector.Unprotect("dpapi:AAAA"));
        Assert.Null(SecretProtector.Unprotect("keyring:written-on-another-os"));
    }

    [Fact]
    public void Off_windows_a_secret_goes_to_the_keyring_or_is_refused_never_plain()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("keyring path is macOS/Linux");
        string token;
        try { token = SecretProtector.Protect("s3cr3t-value"); }
        catch (IOException) { return; } // no keyring (CI): refused
        try
        {
            Assert.StartsWith("keyring:", token, StringComparison.Ordinal);
            Assert.Equal("s3cr3t-value", SecretProtector.Unprotect(token));
        }
        finally { SecretProtector.Delete(token); }
    }

    [Fact]
    public void LocalState_migrates_plain_secrets_and_keeps_unreadable_ones()
    {
        var env = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
        // "plain": written by an older build off Windows; "foreign": DPAPI from another user/machine (unreadable here).
        File.WriteAllText(StatePath, $$"""{ "secrets": { "{{env}}": { "plain": "old-plain-value", "foreign": "dpapi:AAAA" } } }""");

        var state = LocalState.Load(_root);
        Assert.Equal(["plain"], state.CurrentValues(env).Keys);
        try { state.Save(); }
        catch (IOException) when (!OperatingSystem.IsWindows())
        {
            Assert.Equal("old-plain-value", Secrets()["plain"]); // no keyring: refused, file untouched
            return;
        }

        var saved = Secrets();
        Assert.True(SecretProtector.IsProtected(saved["plain"]));
        Assert.DoesNotContain("old-plain-value", File.ReadAllText(StatePath));
        Assert.Equal("dpapi:AAAA", saved["foreign"]);
        var before = File.ReadAllBytes(StatePath);
        state.Save();
        Assert.Equal(before, File.ReadAllBytes(StatePath)); // unchanged secrets aren't re-protected
        Assert.Equal("old-plain-value", LocalState.Load(_root).CurrentValues(env)["plain"]);

        state.Remove(env, "plain"); // off Windows this also deletes the keyring entry on save
        state.Save();
        Assert.Equal(["foreign"], Secrets().Keys);

        Dictionary<string, string> Secrets() => JsonNode.Parse(File.ReadAllText(StatePath))!["secrets"]![env.ToString()]!.AsObject()
            .ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>());
    }
}
