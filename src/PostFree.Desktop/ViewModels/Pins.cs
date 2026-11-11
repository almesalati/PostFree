using PostFree.Core.Http;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Items pinned to the top of their pane (environments, brokers, database connections, playbooks), first in quick open too. Pins are
/// personal: they live in this computer's local state (<c>.postfree/state.json</c>), never in the workspace files.
/// </summary>
// NOTE: a playbook is pinned by its path, so renaming or moving it unpins it; the others are pinned by id.
public sealed class Pins(WorkspaceViewModel ws)
{
    /// <summary>The local-state scope pins are kept under.</summary>
    static readonly Guid Scope = new("00000000-0000-0000-0000-0000000000f1");

    public const string EnvironmentKind = "environment:", BrokerKind = "broker:", ConnectionKind = "connection:", PlaybookKind = "playbook:";

    public static string Environment(Guid id) => EnvironmentKind + id;
    public static string Broker(Guid id) => BrokerKind + id;
    public static string Connection(Guid id) => ConnectionKind + id;
    public static string Playbook(string path) => PlaybookKind + path;

    public bool IsPinned(string key) => ws.State.CurrentValue(Scope, key) is not null;

    /// <summary>Pins or unpins; the pane showing that kind rebuilds (<see cref="Changed"/>).</summary>
    public void Set(string key, bool pinned)
    {
        if (pinned == IsPinned(key)) return;
        if (pinned) ws.State.Set(Scope, key, "1");
        else ws.State.Remove(Scope, key);
        ws.SaveState();
        Changed?.Invoke(key);
    }

    public void Toggle(string key) => Set(key, !IsPinned(key));

    /// <summary>A pin changed: its key, whose kind prefix (<see cref="BrokerKind"/>…) says which pane cares.</summary>
    public event Action<string>? Changed;
}
