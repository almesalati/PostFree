using System.Net;
using System.Text.Json;
using PostFree.Core.Storage;

namespace PostFree.Core.Http;

/// <summary>Persists a <see cref="CookieContainer"/> to &lt;workspace&gt;/.postfree/cookies.json and backs the cookie-manager UI.</summary>
public static class CookieJar
{
    sealed record StoredCookie(string Name, string Value, string Domain, string Path, DateTime Expires, bool Secure, bool HttpOnly);

    public static string FilePath(string workspaceRoot) => Path.Combine(workspaceRoot, WorkspaceStore.LocalDir, "cookies.json");

    public static CookieContainer Load(string workspaceRoot)
    {
        var container = new CookieContainer();
        var path = FilePath(workspaceRoot);
        if (!File.Exists(path)) return container;
        foreach (var c in JsonSerializer.Deserialize<List<StoredCookie>>(File.ReadAllText(path), WorkspaceStore.Json) ?? [])
            container.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain) { Expires = c.Expires, Secure = c.Secure, HttpOnly = c.HttpOnly });
        return container;
    }

    static readonly Lock Writer = new();

    /// <summary>One save at a time, each of the container as it is when its turn comes: the last one on disk is never an older one.</summary>
    public static void Save(CookieContainer container, string workspaceRoot)
    {
        var path = FilePath(workspaceRoot);
        lock (Writer)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var cookies = List(container).Select(c => new StoredCookie(c.Name, c.Value, c.Domain, c.Path, c.Expires, c.Secure, c.HttpOnly));
            WorkspaceStore.WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(cookies, WorkspaceStore.Json));
        }
    }

    public static IReadOnlyList<Cookie> List(CookieContainer container) => [.. container.GetAllCookies().Where(c => !c.Expired)];

    /// <summary>Adding an expired copy makes the container drop the matching cookie.</summary>
    public static void Delete(CookieContainer container, Cookie cookie) =>
        container.Add(new Cookie(cookie.Name, "", cookie.Path, cookie.Domain) { Expires = DateTime.Now.AddDays(-1) });

    public static void Clear(CookieContainer container)
    {
        foreach (var c in List(container)) Delete(container, c);
    }
}
