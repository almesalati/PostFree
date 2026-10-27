namespace PostFree.Core.Scripting;

/// <summary>Script sandbox limits and capabilities (Preferences → Scripting).</summary>
public sealed record ScriptOptions
{
    public static readonly ScriptOptions Default = new();

    public int TimeoutMs { get; init; } = 10_000;
    public int MemoryMb { get; init; } = 256;
    public int RecursionLimit { get; init; } = 256;
    /// <summary><c>pm.sendRequest</c>: scripts may make their own HTTP calls.</summary>
    public bool AllowSendRequest { get; init; } = true;
    /// <summary>Wraps scripts in "use strict".</summary>
    public bool StrictMode { get; init; }
}
