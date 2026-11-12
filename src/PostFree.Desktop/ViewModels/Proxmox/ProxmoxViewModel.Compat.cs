using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>The server's Proxmox VE version, for the features that changed between versions (<see cref="PveFeatures"/>).</summary>
public sealed partial class ProxmoxViewModel
{
    /// <summary>The version of the server <paramref name="s"/> talks to, read once; null when it can't be read (then the newest API is assumed).</summary>
    internal async Task<Version?> VersionAsync(PveSession s)
    {
        if (s.VersionRead) return s.ApiVersion;
        try
        {
            var version = (await Client(s).VersionAsync(CancellationToken.None)).Number;
            (s.ApiVersion, s.VersionRead) = (version, true);
        }
        catch (Exception ex) when (ex is ArgumentException || IsNetworkError(ex)) { }
        return s.ApiVersion;
    }
}
