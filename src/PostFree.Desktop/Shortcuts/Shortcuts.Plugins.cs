namespace PostFree.Desktop.Shortcuts;

/// <summary>Shortcuts declared by plugins' manifests that won their keys (MainViewModel.Plugins.cs), each under its plugin's name in the cheat sheet. Set once at startup.</summary>
public static partial class AppShortcuts
{
    public static IReadOnlyList<Shortcut> PluginKeys { get; private set; } = [];

    public static void SetPluginKeys(IReadOnlyList<Shortcut> keys) => PluginKeys = keys;
}
