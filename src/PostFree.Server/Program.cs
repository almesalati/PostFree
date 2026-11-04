using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PostFree.Server.Common;
using PostFree.Server.Data;
using PostFree.Server.Features.Admin;
using PostFree.Server.Features.Git;
using PostFree.Server.Features.Monitors;
using PostFree.Server.Features.Realtime;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddOptions<StorageOptions>().BindConfiguration(StorageOptions.Section).ValidateDataAnnotations().ValidateOnStart();
// Lambda reads the connection string lazily so test hosts can override it.
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(config.GetConnectionString("Postgres")));

builder.Services.AddIdentityApiEndpoints<User>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, GitBasicHandler>(GitBasicHandler.SchemeName, null);
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AdminEndpoints.Policy, p => p.RequireAuthenticatedUser().AddRequirements(new AdminRequirement()));
// Rejects disabled/deleted accounts on every scheme and decides the Admin policy, with a short per-user cache.
builder.Services.AddMemoryCache();
builder.Services.AddScoped<IAuthorizationHandler, AccountStatusHandler>();
// Browsers can't put an Authorization header on a WebSocket; SignalR then sends the bearer token as ?access_token=.
builder.Services.Configure<BearerTokenOptions>(IdentityConstants.BearerScheme, o => o.Events.OnMessageReceived = ctx =>
{
    if (ctx.Request.Path.StartsWithSegments("/hubs") && ctx.Request.Query["access_token"].ToString() is { Length: > 0 } token)
        ctx.Token = token;
    return Task.CompletedTask;
});

// NOTE: 1 MB per hub message so whole item files fit; raise it if items carry huge bodies.
builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 1024 * 1024);
builder.Services.AddSingleton<PresenceTracker>();
builder.Services.AddSingleton<WorkspaceMirrors>();
builder.Services.AddSingleton<RepoLocks>();
builder.Services.AddSingleton<MonitorScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MonitorScheduler>());
// Admin server log: a ring buffer fed like any logging provider, streamed to watching admins through the hub.
builder.Services.AddSingleton<ServerLog>();
builder.Services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<ServerLog>());
builder.Services.AddHostedService<ServerLogStream>();
builder.Services.AddSingleton<RequestCounter>();

// Bearer tokens are DataProtection-encrypted: the key ring must survive container restarts.
builder.Services.AddDataProtection()
    .SetApplicationName("PostFree")
    .PersistKeysToFileSystem(new DirectoryInfo(config[$"{StorageOptions.Section}:KeysPath"] ?? throw new InvalidOperationException("Storage:KeysPath is required.")));

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    // NOTE: trusts any proxy (container network address isn't known up front). Pin KnownProxies if the port is exposed directly.
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>();
builder.Services.AddOpenApi();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.Migrate();
    await AdminBootstrap.RunAsync(scope.ServiceProvider, config);
}

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.Use(app.Services.GetRequiredService<RequestCounter>().Middleware); // request and error rates for the admin overview
app.UseStatusCodePages();
// SignalR closes its hub connections as soon as the app starts stopping, but Kestrel keeps listening a moment longer, and clients
// reconnect at once: a connection opened then is never closed and holds shutdown open until the shutdown timeout. Refuse them;
// clients retry on their reconnect schedule.
app.Use((ctx, next) =>
{
    if (!app.Lifetime.ApplicationStopping.IsCancellationRequested || !ctx.Request.Path.StartsWithSegments("/hubs")) return next(ctx);
    ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    return Task.CompletedTask;
});

if (app.Environment.IsDevelopment()) app.MapOpenApi();
app.MapHealthChecks("/health");
app.MapGroup("/auth").WithTags("Auth").AddEndpointFilter(AdminEndpoints.RegistrationGate).MapIdentityApi<User>();
app.MapEndpoints();

app.Run();

public partial class Program;
