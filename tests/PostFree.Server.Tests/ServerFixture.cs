using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;
using Testcontainers.PostgreSql;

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
    public IServiceProvider Services => _factory.Services;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString())
            .UseSetting("Storage:ReposPath", ReposPath)
            .UseSetting("Storage:KeysPath", Path.Combine(_root.FullName, "keys")));
        _factory.UseKestrel(0);
        _factory.StartServer();
        BaseAddress = _factory.ClientOptions.BaseAddress;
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
}
