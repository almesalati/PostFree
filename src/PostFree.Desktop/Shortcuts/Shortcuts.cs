namespace PostFree.Desktop.Shortcuts;

/// <summary>One keyboard shortcut, shown in the cheat sheet (F1) and in tooltips/menus.</summary>
public sealed record Shortcut(string Keys, string Action, string Area);

/// <summary>
/// Every shortcut in the app, grouped by area. Each area lives in its own partial file
/// (Shortcuts.Global.cs, Shortcuts.Sidebar.cs, Shortcuts.Request.cs, Shortcuts.Grpc.cs, Shortcuts.Response.cs, Shortcuts.Drafts.cs) next to the code that binds it.
/// </summary>
public static partial class AppShortcuts
{
    public static IEnumerable<Shortcut> All => Global.Concat(Sidebar).Concat(Request).Concat(Grpc).Concat(Response).Concat(Drafts);
}
