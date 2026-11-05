namespace PostFree.Plugins;

/// <summary>The version of this contract.</summary>
public static class PluginApi
{
    /// <summary>The contract version as major.minor. A plugin whose manifest says <c>apiVersion</c> M.N runs on a host
    /// with the same major and a minor of at least N. Additive changes bump the minor; breaking changes bump the major.
    /// A property, not a constant, so a plugin reading it sees the host's value and not the one it was compiled against.</summary>
    public static string Version => "1.0";
}
