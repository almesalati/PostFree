using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Git;
using PostFree.Core.Http;
using PostFree.Core.Server;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Optional server account. The refresh token (and last known profile, so the UI can show who is signed in while
/// offline) is persisted through <see cref="SecretProtector"/> (DPAPI on Windows, Keychain/libsecret elsewhere).
/// Nothing here ever blocks startup: keyring calls may start a process, so they run on the thread pool.
/// </summary>
public sealed partial class ServerSession(AppSettings settings) : ObservableObject
{
    static readonly string SessionPath = Path.Combine(Ui.AppDataPath, "session.bin");

    static readonly Lock Gate = new();
    static long persistSeq, writtenSeq;

    sealed record Saved(string ServerUrl, string RefreshToken, MeResponse Me);

    public PostFreeClient? Client { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedIn), nameof(IsSignedOut), nameof(UserLabel))]
    public partial MeResponse? Me { get; private set; }

    [ObservableProperty] public partial bool IsOnline { get; private set; }
    /// <summary>Non-blocking connection status, e.g. "Server unreachable".</summary>
    [ObservableProperty] public partial string Status { get; private set; } = "";

    public bool IsSignedIn => Me is not null;
    public bool IsSignedOut => Me is null;
    public string UserLabel => Me is null ? "" : Me.DisplayName is { Length: > 0 } name ? name : Me.Email;
    public string ServerUrl => settings.ServerUrl;

    /// <summary>Commit author: the signed-in user, else the local name/email from settings.</summary>
    public GitAuthor Author => Me is { } me ? new(UserLabel, me.Email) : new(settings.GitName, settings.GitEmail);

    /// <summary>Resumes the persisted session, if any. Offline or failing server: keep the session, report status.</summary>
    public async Task StartAsync()
    {
        if (await Task.Run(Read) is not { } saved) return;
        Client = NewClient(saved.ServerUrl);
        Client.Resume(saved.RefreshToken);
        Me = saved.Me;
        await EnsureOnlineAsync();
    }

    /// <summary>Re-checks the server; true when reachable and the session is valid.</summary>
    public async Task<bool> EnsureOnlineAsync()
    {
        if (Client is null) return false;
        try
        {
            Me = await Client.MeAsync();
            SetOnline();
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Fail(ex);
            return false;
        }
    }

    public async Task SignInAsync(string serverUrl, string email, string password, bool register, string? displayName)
    {
        var client = NewClient(serverUrl);
        if (register) await client.RegisterAsync(email, password);
        await client.LoginAsync(email, password);
        var me = register && !string.IsNullOrWhiteSpace(displayName)
            ? await client.UpdateMeAsync(displayName.Trim())
            : await client.MeAsync();
        (Client, Me) = (client, me);
        settings.ServerUrl = serverUrl;
        settings.Save();
        SetOnline();
    }

    public void SignOut()
    {
        Client?.Logout();
        (Client, Me, IsOnline, Status) = (null, null, false, "");
        var seq = Interlocked.Increment(ref persistSeq);
        _ = Task.Run(() =>
        {
            lock (Gate)
            {
                writtenSeq = seq;
                try
                {
                    if (ReadStored() is { } stored) SecretProtector.Delete(stored);
                    File.Delete(SessionPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
            }
        });
    }

    /// <summary>Git credentials with a fresh access token; null when signed out. Throws when the server is unreachable.
    /// <paramref name="forceRefresh"/>: get a new token even if the current one looks valid (the server refused it).</summary>
    public async Task<GitCredentials?> GitCredentialsAsync(bool forceRefresh = false)
    {
        if (Client is not { } client) return null;
        try
        {
            if (forceRefresh && client.RefreshToken is not null) await client.RefreshAsync();
            var token = await client.GetAccessTokenAsync();
            SetOnline();
            return () => ("postfree", token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Fail(ex);
            throw;
        }
    }

    void SetOnline()
    {
        (IsOnline, Status) = (true, "");
        Persist(); // refresh tokens rotate; keep the newest
    }

    /// <summary>The server refused the session even after a refresh (git sync): sign out and say why.</summary>
    public void Expire() => Fail(new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized));

    void Fail(Exception ex)
    {
        IsOnline = false;
        if (ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
        {
            SignOut();
            Status = "Session expired: sign in again";
        }
        // The server answers a disabled account's calls with 403 (its account check runs after authentication).
        else if (ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden })
        {
            SignOut();
            Status = "Account disabled: ask the server admin";
        }
        else Status = ex is HttpRequestException { StatusCode: not null } ? ex.Message : "Server unreachable: working offline";
    }

    static PostFreeClient NewClient(string url) =>
        new(new HttpClient { BaseAddress = new Uri(url.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(20) });

    void Persist()
    {
        if (Client?.RefreshToken is not { } token || Me is null) return;
        var json = JsonSerializer.Serialize(new Saved(settings.ServerUrl, token, Me));
        var seq = Interlocked.Increment(ref persistSeq);
        _ = Task.Run(() =>
        {
            lock (Gate)
            {
                // Refresh tokens rotate: a write queued behind a newer one (or behind a sign-out) would store a dead token.
                if (seq < writtenSeq) return;
                writtenSeq = seq;
                try
                {
                    var stored = SecretProtector.Protect(json, ReadStored());
                    Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
                    File.WriteAllText(SessionPath, stored);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { /* stays signed in for this run */ }
            }
        });
    }

    /// <summary>The <see cref="SecretProtector"/> token on disk; null when missing or in the pre-SecretProtector raw DPAPI format.</summary>
    static string? ReadStored()
    {
        try { return File.Exists(SessionPath) && File.ReadAllText(SessionPath) is var text && SecretProtector.IsProtected(text) ? text : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    static Saved? Read()
    {
        try
        {
            if (!File.Exists(SessionPath)) return null;
            if (ReadStored() is { } stored)
                return SecretProtector.Unprotect(stored) is { } json ? JsonSerializer.Deserialize<Saved>(json) : null;
            // Older builds wrote raw DPAPI bytes; the next Persist rewrites it in the new format.
            return OperatingSystem.IsWindows()
                ? JsonSerializer.Deserialize<Saved>(ProtectedData.Unprotect(File.ReadAllBytes(SessionPath), null, DataProtectionScope.CurrentUser))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null; // unreadable (other user/machine): just start signed out
        }
    }
}
