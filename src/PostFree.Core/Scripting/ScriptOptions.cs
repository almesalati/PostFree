namespace PostFree.Core.Scripting;

/// <summary>Script sandbox limits and capabilities (Preferences → Scripting).</summary>
// Settable, not init, for the same JSON reason as HttpOptions; change values with `with`.
public sealed record ScriptOptions
{
    public static readonly ScriptOptions Default = new();

    public int TimeoutMs { get; set; } = 10_000;
    public int MemoryMb { get; set; } = 256;
    public int RecursionLimit { get; set; } = 256;
    /// <summary><c>pm.sendRequest</c>: scripts may make their own HTTP calls.</summary>
    public bool AllowSendRequest { get; set; } = true;
    /// <summary>Scripts may upload files from outside the workspace folder (never from .postfree, .git or the app data folder).
    /// See <see cref="ScriptFiles"/>.</summary>
    public bool AllowFilesOutsideWorkspace { get; set; }
    /// <summary><c>pm.environment.set</c> also writes the shared initial value of a non-secret variable (adding the variable when
    /// the environment lacks it), not only this computer's current value. Applied by the app after a run.</summary>
    public bool PersistToInitialValues { get; set; }
    /// <summary>Wraps scripts in "use strict".</summary>
    public bool StrictMode { get; set; }
}
