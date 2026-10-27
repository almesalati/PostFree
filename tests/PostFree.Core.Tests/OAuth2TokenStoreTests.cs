using System.Net;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

/// <summary>Fetched OAuth2 tokens live in local state (keyed by the auth owner's Id), never in the workspace files.</summary>
public sealed class OAuth2TokenStoreTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-oauth-" + Guid.NewGuid().ToString("N"));
    readonly Fake _server = new();
    readonly HttpEngine _engine;
    readonly Dictionary<Guid, OAuth2Token> _stored = [];

    public OAuth2TokenStoreTests()
    {
        Directory.CreateDirectory(_root);
        _engine = new HttpEngine(new CookieContainer(), _server);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Records the Authorization header of each request; /token answers like an OAuth2 token endpoint.</summary>
    sealed class Fake : HttpMessageHandler
    {
        public List<(string Path, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Requests.Add((r.RequestUri!.AbsolutePath, r.Headers.Authorization?.ToString()));
            var json = r.RequestUri.AbsolutePath == "/token" ? """{"access_token":"fresh","expires_in":3600}""" : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    static AuthConfig OAuth2(string? accessToken = null)
    {
        var auth = new AuthConfig { Type = AuthType.OAuth2, Values = { [AuthKeys.TokenUrl] = "http://api.test/token", [AuthKeys.ClientId] = "cid" } };
        if (accessToken is not null) auth.Values[AuthKeys.AccessToken] = accessToken;
        return auth;
    }

    async Task<string?> SendAuthorization(RequestItem request)
    {
        var vars = new VariableContext { Environment = { ["tok"] = "from-var" }, StoredTokens = id => _stored.GetValueOrDefault(id) };
        await _engine.SendAsync(request, vars, TestContext.Current.CancellationToken);
        return _server.Requests[^1].Authorization;
    }

    static OAuth2Token Token(string value, TimeSpan expiresIn) => new(value, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + expiresIn);

    [Fact]
    public async Task Engine_uses_the_locally_stored_token_of_the_request_or_of_the_folder_it_inherits_from()
    {
        var request = new RequestItem { Method = "GET", Url = "http://api.test/r", Auth = OAuth2() };
        _stored[request.Id] = Token("local-req", TimeSpan.FromHours(1));
        Assert.Equal("Bearer local-req", await SendAuthorization(request));

        var folder = new Folder { Auth = OAuth2() };
        var child = new RequestItem { Method = "GET", Url = "http://api.test/c", Parent = folder }; // Auth: Inherit
        _stored[folder.Id] = Token("local-folder", TimeSpan.FromHours(1));
        Assert.Equal("Bearer local-folder", await SendAuthorization(child));
        Assert.DoesNotContain(_server.Requests, r => r.Path == "/token");
    }

    [Fact]
    public async Task A_token_typed_in_the_file_or_a_variable_there_wins_over_the_stored_one()
    {
        var request = new RequestItem { Method = "GET", Url = "http://api.test/r", Auth = OAuth2("typed") };
        _stored[request.Id] = Token("local", TimeSpan.FromHours(1));
        Assert.Equal("Bearer typed", await SendAuthorization(request));

        request.Auth.Values[AuthKeys.AccessToken] = "{{tok}}";
        Assert.Equal("Bearer from-var", await SendAuthorization(request));
    }

    [Fact]
    public async Task An_expired_stored_token_is_not_sent_and_a_new_one_is_fetched()
    {
        var request = new RequestItem { Method = "GET", Url = "http://api.test/r", Auth = OAuth2() };
        _stored[request.Id] = Token("stale", TimeSpan.FromMinutes(-1));
        Assert.Equal("Bearer fresh", await SendAuthorization(request));
        Assert.Single(_server.Requests, r => r.Path == "/token");
    }

    [Fact]
    public async Task Fetched_token_carries_its_expiry_and_round_trips_through_local_state_protected()
    {
        var token = await _engine.GetOAuth2TokenAsync(OAuth2(), new VariableContext(), TestContext.Current.CancellationToken);
        Assert.Equal("fresh", token.Token);
        Assert.InRange(token.ExpiresAt!.Value - token.FetchedAt, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(60));

        var owner = Guid.NewGuid();
        var state = LocalState.Load(_root);
        state.SetToken(owner, token);
        state.Save();
        if (OperatingSystem.IsWindows()) Assert.DoesNotContain("fresh", File.ReadAllText(Path.Combine(_root, ".postfree", "state.json")));

        var loaded = LocalState.Load(_root);
        Assert.Equal(token, loaded.GetToken(owner));
        loaded.RemoveToken(owner);
        loaded.Save();
        Assert.Null(LocalState.Load(_root).GetToken(owner));
    }
}
