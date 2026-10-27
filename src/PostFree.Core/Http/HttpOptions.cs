namespace PostFree.Core.Http;

/// <summary>App-wide request defaults (Preferences → General/Proxy). A value set on the request itself wins.</summary>
public sealed record HttpOptions
{
    public static readonly HttpOptions Default = new();

    /// <summary>0 = no timeout.</summary>
    public int TimeoutMs { get; init; } = 30_000;
    public bool FollowRedirects { get; init; } = true;
    public int MaxRedirects { get; init; } = 10;
    public bool ValidateCertificates { get; init; } = true;
    /// <summary>"Default", "1.1", "2" or "3".</summary>
    public string HttpVersion { get; init; } = "Default";
    public ProxyOptions Proxy { get; init; } = new();
}

/// <summary>Mode: "System" (OS proxy settings), "None", or "Manual" (<see cref="Http"/>/<see cref="Https"/>, bypassing <see cref="NoProxy"/>).</summary>
public sealed record ProxyOptions
{
    public string Mode { get; init; } = "System";
    /// <summary>host:port or URL.</summary>
    public string Http { get; init; } = "";
    public string Https { get; init; } = "";
    /// <summary>Comma-separated hosts that bypass the proxy, e.g. "localhost,127.0.0.1,*.internal".</summary>
    public string NoProxy { get; init; } = "localhost,127.0.0.1";
}
