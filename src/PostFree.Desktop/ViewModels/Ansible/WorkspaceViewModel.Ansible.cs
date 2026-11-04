using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>The workspace's Ansible project (<see cref="AnsibleViewModel"/>) and its tabs.</summary>
public sealed partial class WorkspaceViewModel
{
    AnsibleViewModel? _ansible;

    public AnsibleViewModel Ansible => _ansible ??= new(this);

    /// <summary>Constructor: reads ansible/ on the pool.</summary>
    void StartAnsible() => _ = Ansible.ReloadAsync();

    /// <summary>The playbook editor of ansible/<paramref name="path"/> (one tab per file); the file is read on the pool.</summary>
    public Task OpenAnsiblePlaybookAsync(string path, bool select = true) => OpenAnsibleAsync(path, () => new PlaybookTabViewModel(this, path), select);

    public Task OpenAnsibleInventoryAsync(string path, bool select = true) => OpenAnsibleAsync(path, () => new InventoryTabViewModel(this, path), select);

    public Task OpenAnsibleRoleAsync(string name, bool select = true) =>
        OpenAnsibleAsync($"{WorkspaceStore.AnsibleRolesDir}/{name}", () => new RoleTabViewModel(this, name), select);

    async Task OpenAnsibleAsync(string path, Func<AnsibleTabViewModel> create, bool select)
    {
        _ = Perf.Rendered("ansible tab open → rendered", Perf.Now);
        if (Tabs.OfType<AnsibleTabViewModel>().FirstOrDefault(t => t.Path == path) is not { } tab)
        {
            var created = create();
            if (!await created.LoadAsync()) return;
            if (Tabs.OfType<AnsibleTabViewModel>().FirstOrDefault(t => t.Path == path) is { } opened) tab = opened; // opened meanwhile
            else Tabs.Add(tab = created);
        }
        if (select) SelectedTab = tab;
    }

    /// <summary>A run tab for <paramref name="playbook"/> (one per playbook; the first playbook when null).</summary>
    public AnsibleRunTabViewModel OpenAnsibleRun(string? playbook)
    {
        playbook ??= Ansible.Files.FirstOrDefault(f => f.Kind == AnsibleFileKind.Playbook)?.Path;
        var tab = Tabs.OfType<AnsibleRunTabViewModel>().FirstOrDefault(t => t.Playbook == playbook);
        if (tab is null) Tabs.Add(tab = new AnsibleRunTabViewModel(this, playbook));
        SelectedTab = tab;
        return tab;
    }

    /// <summary>A remote change, delete (<paramref name="content"/> null) or move of a file under ansible/; false when it isn't one.</summary>
    bool ApplyRemoteAnsible(string path, string? content, string? movedTo = null)
    {
        if (!Store.IsAnsiblePath(path) || !DatabasesViewModel.ApplyRemoteFile(path, content, movedTo)) return false;
        _ = Ansible.ReloadAsync();
        return true;
    }

    // Editor tabs in the session by their path under ansible/ (unsaved edits are asked about on exit, so only the file is kept).
    // NOTE: run tabs aren't restored (their log is gone with the process); a "ansible-run" kind with the playbook is the upgrade.
    static SessionTab? CaptureAnsibleTab(TabViewModel tab) => tab switch
    {
        PlaybookTabViewModel p => new("ansible-playbook", null, null, 0, p.Path, null, null, null),
        InventoryTabViewModel i => new("ansible-inventory", null, null, 0, i.Path, null, null, null),
        RoleTabViewModel r => new("ansible-role", null, null, r.SubTab, r.RoleName, null, null, null),
        _ => null,
    };

    /// <summary>Reopens an Ansible tab after the others (its file is read on the pool); always null, so the restore skips the slot.</summary>
    TabViewModel? RestoreAnsibleTab(SessionTab saved)
    {
        if (saved.Draft is not { Length: > 0 } path) return null;
        _ = saved.Kind switch
        {
            "ansible-playbook" => OpenAnsiblePlaybookAsync(path, select: false),
            "ansible-inventory" => OpenAnsibleInventoryAsync(path, select: false),
            _ => OpenAnsibleRoleAsync(path, select: false),
        };
        return null;
    }
}
