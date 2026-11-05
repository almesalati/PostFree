using System.Reflection;
using System.Runtime.Loader;

namespace PostFree.Core.Plugins;

/// <summary>One plugin's assemblies. Whatever crosses the plugin boundary (the contract, the UI stack, the framework) resolves to the host's copy, so types
/// are the same types; everything else resolves from the plugin's folder through its deps file, so two plugins can use different versions of a library.
/// Never collectible: plugins load and unload only by restarting the app.
/// <para>Nothing here reads a path from a host assembly, whose <c>Location</c> is empty in a single-file publish: falling through to Default finds
/// bundled assemblies by name, and the resolver is built from the plugin's own path.</para></summary>
public sealed class PluginLoadContext(string pluginId, string entryAssemblyPath) : AssemblyLoadContext($"plugin:{pluginId}", isCollectible: false)
{
    static readonly string[] HostSharedPrefixes = ["Avalonia", "FluentAvalonia", "FluentIcons", "SkiaSharp", "HarfBuzzSharp", "MicroCom."];

    readonly AssemblyDependencyResolver _resolver = new(entryAssemblyPath);

    /// <summary>Names the host owns whenever it has them, even if a plugin ships its own copy, because plugin and host pass these types to each other.</summary>
    internal static bool IsHostShared(string name)
    {
        if (name is "PostFree.Plugins.Abstractions" or "CommunityToolkit.Mvvm") return true;
        foreach (var prefix in HostSharedPrefixes)
            if (name.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>The host's copy wins whenever it can satisfy the request, even over a stray copy in the plugin's folder. Asking Default needs no list of
    /// framework names and works in a bundle. A name the host lacks altogether (an Avalonia add-on it does not ship, a System.* package) falls through to the plugin's deps file.
    /// When the host has a lower version: a newer System.* package stays private to the plugin, but a shared name fails, because a parallel Avalonia or contract cannot work.</summary>
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is not { } name) return null;
        var shared = IsHostShared(name);
        if (shared || name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.Win32.", StringComparison.Ordinal))
        {
            try { return Default.LoadFromAssemblyName(assemblyName); }
            // The exception type does not separate "too old" from "absent" (Default reports both as not found), so ask about the name alone.
            catch (Exception ex) when (ex is FileNotFoundException or FileLoadException && !(shared && HostHas(name))) { }
        }
        return _resolver.ResolveAssemblyToPath(assemblyName) is { } path ? LoadFromAssemblyPath(path) : null;
    }

    static bool HostHas(string name)
    {
        try
        {
            Default.LoadFromAssemblyName(new AssemblyName(name));
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException)
        {
            return false;
        }
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName) =>
        _resolver.ResolveUnmanagedDllToPath(unmanagedDllName) is { } path ? LoadUnmanagedDllFromPath(path) : 0;
}
