using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace PostFree.Core.Http;

/// <summary>
/// Protects secrets at rest with the OS keyring. The returned token is what gets written to disk:
/// Windows "dpapi:&lt;base64&gt;" (DPAPI, CurrentUser, no entropy: the format older builds wrote), macOS/Linux "keyring:&lt;id&gt;"
/// with the value in the Keychain (<c>security</c>) or libsecret (<c>secret-tool</c>) under service "PostFree".
/// No keyring: <see cref="Protect"/> throws instead of writing plain text. Calls may start a process: keep them off the UI thread.
/// </summary>
public static class SecretProtector
{
    const string DpapiPrefix = "dpapi:", KeyringPrefix = "keyring:", Service = "PostFree";

    /// <summary>False for plain text written by older builds off Windows (migrate it by protecting it again).</summary>
    public static bool IsProtected(string stored) =>
        stored.StartsWith(DpapiPrefix, StringComparison.Ordinal) || stored.StartsWith(KeyringPrefix, StringComparison.Ordinal);

    /// <summary>Token to store for <paramref name="value"/>. <paramref name="previous"/> (the token it replaces) keeps the same keyring entry.</summary>
    /// <exception cref="IOException">No OS keyring is available; nothing was stored.</exception>
    public static string Protect(string value, string? previous = null)
    {
        if (OperatingSystem.IsWindows())
            return DpapiPrefix + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
        var id = previous is not null && previous.StartsWith(KeyringPrefix, StringComparison.Ordinal) ? previous[KeyringPrefix.Length..] : Guid.NewGuid().ToString("N");
        // Base64 keeps the payload printable (`security -w` prints hex otherwise) and free of quotes and newlines.
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        // `security -i` reads the command from stdin, so the secret never shows on a command line (ps). It exits 0 even when
        // that command fails: the failure only shows on stderr.
        var ok = OperatingSystem.IsMacOS()
            ? Run("security", ["-i"], $"add-generic-password -U -s {Service} -a {id} -l {Service} -w {payload}\n") is (0, _, var error) && string.IsNullOrWhiteSpace(error)
            : Run("secret-tool", ["store", $"--label={Service}", "service", Service, "account", id], payload).Exit == 0;
        return ok ? KeyringPrefix + id : throw new IOException("No OS keyring is available (Keychain or libsecret/secret-tool), so the secret was not saved.");
    }

    /// <summary>The secret, plain text from older builds as-is, or null when it can't be read here (another user or machine, missing entry, no keyring).</summary>
    public static string? Unprotect(string stored)
    {
        if (stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows()) return null;
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[DpapiPrefix.Length..]), null, DataProtectionScope.CurrentUser)); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
        }
        if (!stored.StartsWith(KeyringPrefix, StringComparison.Ordinal)) return stored;
        if (OperatingSystem.IsWindows()) return null;
        var id = stored[KeyringPrefix.Length..];
        var (exit, output, _) = OperatingSystem.IsMacOS()
            ? Run("security", ["find-generic-password", "-s", Service, "-a", id, "-w"], null)
            : Run("secret-tool", ["lookup", "service", Service, "account", id], null);
        try { return exit == 0 ? Encoding.UTF8.GetString(Convert.FromBase64String(output.Trim())) : null; }
        catch (FormatException) { return null; }
    }

    /// <summary>Best effort: removes the keyring entry behind <paramref name="stored"/>; nothing to do for DPAPI and plain text.</summary>
    public static void Delete(string stored)
    {
        if (OperatingSystem.IsWindows() || !stored.StartsWith(KeyringPrefix, StringComparison.Ordinal)) return;
        var id = stored[KeyringPrefix.Length..];
        _ = OperatingSystem.IsMacOS()
            ? Run("security", ["delete-generic-password", "-s", Service, "-a", id], null)
            : Run("secret-tool", ["clear", "service", Service, "account", id], null);
    }

    /// <summary>Exit code (-1 when the tool is missing), stdout, stderr.</summary>
    static (int Exit, string Output, string Error) Run(string tool, string[] args, string? input)
    {
        var psi = new ProcessStartInfo(tool) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            p.StandardInput.Write(input ?? "");
            p.StandardInput.Close();
            var output = p.StandardOutput.ReadToEnd();
            var error = p.StandardError.ReadToEnd(); // tiny outputs: sequential reads can't fill a pipe and deadlock
            p.WaitForExit();
            return (p.ExitCode, output, error);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException) { return (-1, "", ""); }
    }
}
