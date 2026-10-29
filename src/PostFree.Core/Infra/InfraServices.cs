using System.Diagnostics;
using System.Net.Sockets;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Infra;

/// <summary>Result of one health check; <see cref="Status"/> is the HTTP status (null for TCP checks and failures).</summary>
public sealed record HealthResult(Guid ServiceId, bool Up, int? Status, TimeSpan Elapsed, string? Error);

/// <summary>Services as endpoints: their URL, and up/down checks.</summary>
public static class InfraServices
{
    public const int DefaultTimeoutSeconds = 10;

    /// <summary>The service's URL: <see cref="ServiceItem.Url"/>, else protocol://host:port; null when it has neither.</summary>
    public static string? UrlOf(ServiceItem service)
    {
        if (!string.IsNullOrWhiteSpace(service.Url)) return service.Url.Trim();
        if (string.IsNullOrWhiteSpace(service.Host)) return null;
        var protocol = string.IsNullOrWhiteSpace(service.Protocol) ? "tcp" : service.Protocol.Trim();
        var host = service.Host.Trim();
        return service.Port is { } port ? $"{protocol}://{host}:{port}" : $"{protocol}://{host}";
    }

    /// <summary>HTTP(S): a GET through <paramref name="engine"/> (proxy, TLS, timeouts as for requests); other protocols: a TCP connect.
    /// Network failures and timeouts come back as Up = false; cancelling <paramref name="ct"/> throws.</summary>
    public static async Task<HealthResult> CheckAsync(ServiceItem service, HttpEngine engine, VariableContext vars, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        HealthResult Down(string error) => new(service.Id, false, null, sw.Elapsed, error);
        if (UrlOf(service) is not { } raw) return Down("No URL or host");
        var url = vars.Resolve(raw);
        var seconds = service.Health?.TimeoutSeconds is int s and > 0 ? s : DefaultTimeoutSeconds;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Down($"Invalid URL: {url}");
            if (uri.Scheme is "http" or "https")
            {
                var path = service.Health?.Path;
                // Auth None: no collection to inherit from (a parentless Inherit resolves to None anyway; explicit for clarity).
                var request = new RequestItem
                {
                    Url = string.IsNullOrWhiteSpace(path) ? url : url.TrimEnd('/') + "/" + path.Trim().TrimStart('/'),
                    Auth = new AuthConfig { Type = AuthType.None },
                };
                var res = await engine.SendAsync(request, vars, timeout.Token).ConfigureAwait(false);
                var up = service.Health?.ExpectStatus is { } expect ? res.StatusCode == expect : res.StatusCode is >= 200 and < 400;
                return new(service.Id, up, res.StatusCode, sw.Elapsed, up ? null : $"HTTP {res.StatusCode} {res.ReasonPhrase}".TrimEnd());
            }
            if (uri.Port <= 0) return Down("No port");
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(uri.DnsSafeHost, uri.Port, timeout.Token).ConfigureAwait(false);
            return new(service.Id, true, null, sw.Elapsed, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Down($"Timed out after {seconds} s");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Down(ex.Message);
        }
    }

    /// <summary>Checks every service, a few at a time; results in input order (a service without an endpoint is Up = false).</summary>
    public static async Task<IReadOnlyList<HealthResult>> CheckAllAsync(IEnumerable<ServiceItem> services, HttpEngine engine, VariableContext vars, CancellationToken ct = default)
    {
        var list = services.ToList();
        var results = new HealthResult[list.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, list.Count), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (i, token) => results[i] = await CheckAsync(list[i], engine, vars, token).ConfigureAwait(false)).ConfigureAwait(false);
        return results;
    }
}
