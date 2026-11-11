namespace PostFree.Desktop.Shortcuts;

/// <summary>
/// One keyboard shortcut, shown in the cheat sheet (F1) and in tooltips/menus. <see cref="Keys"/> is the effective text: the user's
/// override from Preferences → Keyboard, else <see cref="DefaultKeys"/> (Shortcuts.Keys.cs).
/// </summary>
public sealed record Shortcut(string DefaultKeys, string Action, string Area)
{
    public string Keys => AppShortcuts.KeysOf(this);

    /// <summary>Handled by a control or a key pattern (Ctrl+1…9, A-Z, completion, Alt+Up / Alt+Down) rather than the gesture lookup: listed, not rebindable.</summary>
    public bool Fixed { get; init; }
}

/// <summary>
/// Every shortcut in the app, grouped by area. Each area lives in its own partial file
/// (Shortcuts.Global.cs, Shortcuts.Sidebar.cs, Shortcuts.Request.cs, Shortcuts.Grpc.cs, Shortcuts.Response.cs, Shortcuts.Drafts.cs, Shortcuts.Diff.cs, Shortcuts.Sql.cs, Shortcuts.Erd.cs, Shortcuts.Brokers.cs, Shortcuts.Proxmox.cs, Shortcuts.Scripts.cs, Shortcuts.Hosts.cs, Shortcuts.Terminal.cs, Shortcuts.Rdp.cs, Shortcuts.Vnc.cs, Shortcuts.Ansible.cs, Shortcuts.ServerOps.cs) next to the code that binds it.
/// </summary>
public static partial class AppShortcuts
{
    public static IEnumerable<Shortcut> All => Global.Concat(Sidebar).Concat(Request).Concat(Grpc).Concat(Response).Concat(Drafts).Concat(Diff).Concat(Sql).Concat(Erd).Concat(BrokerKeys).Concat(ProxmoxKeys).Concat(ScriptKeys).Concat(HostKeys).Concat(TerminalKeys).Concat(Rdp).Concat(Vnc).Concat(AnsibleKeys).Concat(ServerOpsKeys).Concat(PluginKeys);
}
