using LibGit2Sharp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PostFree.Core.Server;
using PostFree.Core.Storage;
using PostFree.Server.Common;
using PostFree.Server.Data;
using Testcontainers.PostgreSql;
using Workspace = PostFree.Core.Model.Workspace;

[assembly: AssemblyFixture(typeof(PostFree.Server.Tests.ServerFixture))]

namespace PostFree.Server.Tests;

/// <summary>One Postgres container + one real Kestrel server (git clients need a real port) for the whole assembly.</summary>
public sealed class ServerFixture : IAsyncLifetime
{
    public const string Password = "Passw0rd!";

    readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17").Build();
    readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("postfree-server-tests-");
    WebApplicationFactory<Program> _factory = null!;

    public Uri BaseAddress { get; private set; } = null!;
    public string ReposPath => Path.Combine(_root.FullName, "repos");
    public string MirrorsPath => Path.Combine(_root.FullName, "mirrors");
    public IServiceProvider Services => _factory.Services;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();
        _factory = StartServer(null);
        BaseAddress = _factory.ClientOptions.BaseAddress;
    }

    /// <summary>
    /// Starts a server on a real port. <paramref name="database"/> null is the shared one; anything else is a separate
    /// database (created by the migrations) with its own storage folders, for tests that need their own server state.
    /// Startup failures throw. The caller disposes extra servers.
    /// </summary>
    public WebApplicationFactory<Program> StartServer(string? database, params (string Key, string? Value)[] settings) =>
        StartServer(database, 0, null, settings);

    /// <summary><paramref name="port"/> 0 picks a free one (pass the old port to restart a server in place); <paramref name="services"/> overrides registrations.</summary>
    public WebApplicationFactory<Program> StartServer(string? database, int port, Action<IServiceCollection>? services, params (string Key, string? Value)[] settings)
    {
        var connection = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString());
        if (database is not null) connection.Database = database;
        var dir = database is null ? _root.FullName : Path.Combine(_root.FullName, "servers", database);
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Postgres", connection.ConnectionString)
                .UseSetting("Storage:ReposPath", Path.Combine(dir, "repos"))
                .UseSetting("Storage:KeysPath", Path.Combine(dir, "keys"))
                .UseSetting("Storage:MirrorsPath", Path.Combine(dir, "mirrors"));
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            if (services is not null) b.ConfigureServices(services);
        });
        factory.UseKestrel(o => o.Listen(System.Net.IPAddress.Loopback, port)); // a free port per server (UseKestrel(0) ends up on localhost:5000)
        try
        {
            factory.StartServer();
        }
        catch
        {
            factory.Dispose();
            throw;
        }
        return factory;
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _postgres.DisposeAsync();
        Repos.Delete(_root.FullName);
    }

    public HttpClient CreateHttpClient() => new() { BaseAddress = BaseAddress };

    public PostFreeClient CreateClient() => new(CreateHttpClient());

    /// <summary>Registers a fresh user and returns a logged-in client.</summary>
    public async Task<PostFreeClient> NewUserAsync()
    {
        var client = CreateClient();
        var email = $"{Guid.NewGuid():N}@test.local";
        await client.RegisterAsync(email, Password, TestContext.Current.CancellationToken);
        await client.LoginAsync(email, Password, TestContext.Current.CancellationToken);
        return client;
    }

    public string NewTempDir() => Directory.CreateDirectory(Path.Combine(_root.FullName, "clones", Guid.NewGuid().ToString("N"))).FullName;

    public async Task WithDbAsync(Func<AppDbContext, Task> action)
    {
        await using var scope = Services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <summary>
    /// Clones the workspace repo (or reuses <paramref name="dir"/>), lets <paramref name="edit"/> change it through
    /// <see cref="WorkspaceStore"/>, commits everything and pushes to main. Returns the clone directory.
    /// </summary>
    public string Push(PostFreeClient user, Guid workspaceId, Action<WorkspaceStore, Workspace> edit, string? dir = null)
    {
        var creds = new UsernamePasswordCredentials { Username = "postfree", Password = user.AccessToken };
        if (dir is null)
        {
            dir = NewTempDir();
            Repository.Clone(user.GitUrl(workspaceId).ToString(), dir, new CloneOptions { FetchOptions = { CredentialsProvider = (_, _, _) => creds } });
        }
        edit(new WorkspaceStore(dir), WorkspaceStore.Create(dir, "Test"));

        using var repo = new Repository(dir);
        Commands.Stage(repo, "*");
        var sig = new Signature("Test", "test@test.local", DateTimeOffset.UtcNow);
        repo.Commit("Update", sig, sig, new CommitOptions { AllowEmptyCommit = true });
        repo.Network.Push(repo.Network.Remotes["origin"], $"{repo.Head.CanonicalName}:refs/heads/main", new PushOptions
        {
            CredentialsProvider = (_, _, _) => creds,
            OnPushStatusError = e => throw new InvalidOperationException($"Push rejected: {e.Message}"),
        });
        return dir;
    }
}
