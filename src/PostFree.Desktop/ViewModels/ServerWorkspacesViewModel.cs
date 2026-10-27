using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Git;
using PostFree.Core.Server;
using PostFree.Core.Storage;
using LibGit2SharpException = LibGit2Sharp.LibGit2SharpException;

namespace PostFree.Desktop.ViewModels;

/// <summary>My server workspaces: open (clone), create, publish the current one, redeem invites; owners manage members and invites.</summary>
public sealed partial class ServerWorkspacesViewModel(MainViewModel main, ServerSession session, AppSettings settings) : ObservableObject, ICloseable
{
    /// <summary>Where Open and Create put new local copies (settable so tests never write to the user's profile).</summary>
    internal static string DefaultParent { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "PostFree");

    PostFreeClient Client => session.Client ?? throw new InvalidOperationException("Sign in first.");

    public static WorkspaceRole[] Roles { get; } = Enum.GetValues<WorkspaceRole>();

    public ObservableCollection<WorkspaceDto> Workspaces { get; } = [];
    public ObservableCollection<MemberRow> Members { get; } = [];
    public ObservableCollection<InviteDto> Invites { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOwner))]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand), nameof(OpenInFolderCommand), nameof(LeaveCommand), nameof(CreateInviteCommand))]
    public partial WorkspaceDto? Selected { get; set; }

    public bool IsOwner => Selected?.Role == WorkspaceRole.Owner;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial string NewName { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RedeemCommand))]
    public partial string InviteCode { get; set; } = "";

    [ObservableProperty] public partial WorkspaceRole NewInviteRole { get; set; } = WorkspaceRole.Editor;
    [ObservableProperty] public partial string LastInviteCode { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    public partial string Message { get; set; } = "";

    [ObservableProperty] public partial bool IsBusy { get; set; }

    /// <summary>Owners: Editors change main only through pull requests.</summary>
    [ObservableProperty] public partial bool RequirePullRequests { get; set; }

    bool _loadingSettings;

    public bool HasMessage => Message.Length > 0;
    public string CurrentWorkspaceName => main.Workspace?.Name ?? "";

    public event Action? CloseRequested;

    [RelayCommand]
    Task Refresh() => RunAsync(LoadAsync);

    async Task LoadAsync()
    {
        var keep = Selected?.Id;
        Workspaces.Clear();
        foreach (var w in (await Client.ListWorkspacesAsync()).OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)) Workspaces.Add(w);
        var current = main.Workspace is { } ws ? settings.ServerWorkspaces.GetValueOrDefault(ws.Workspace.Root) : default;
        Selected = Workspaces.FirstOrDefault(w => w.Id == keep) ?? Workspaces.FirstOrDefault(w => w.Id == current) ?? Workspaces.FirstOrDefault();
        PublishCurrentCommand.NotifyCanExecuteChanged();
    }

    async partial void OnSelectedChanged(WorkspaceDto? value)
    {
        Members.Clear();
        Invites.Clear();
        LastInviteCode = "";
        SetRequirePullRequests(false);
        if (value is not { Role: WorkspaceRole.Owner }) return;
        await RunAsync(async () =>
        {
            var members = await Client.ListMembersAsync(value.Id);
            var invites = await Client.ListInvitesAsync(value.Id);
            var workspaceSettings = await Client.GetWorkspaceSettingsAsync(value.Id);
            if (Selected != value) return;
            SetRequirePullRequests(workspaceSettings.RequirePullRequests);
            foreach (var m in members) Members.Add(new MemberRow(m, ChangeRoleAsync));
            foreach (var i in invites.Where(i => i.RedeemedAt is null)) Invites.Add(i);
        });
    }

    void SetRequirePullRequests(bool value)
    {
        _loadingSettings = true;
        RequirePullRequests = value;
        _loadingSettings = false;
    }

    async partial void OnRequirePullRequestsChanged(bool value)
    {
        if (_loadingSettings || Selected is not { Role: WorkspaceRole.Owner } ws) return;
        var saved = false;
        await RunAsync(async () =>
        {
            await Client.UpdateWorkspaceSettingsAsync(ws.Id, new WorkspaceSettingsDto(value));
            saved = true;
        });
        if (!saved && Selected == ws) SetRequirePullRequests(!value);
        else if (saved && main.Workspace?.PullRequests is { IsServer: true } source) _ = source.RefreshAsync();
    }

    // ---- Open / create / publish ----

    bool HasSelection() => Selected is not null && !IsBusy;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    Task Open() => OpenAsync(DefaultParent);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    async Task OpenInFolder()
    {
        if (await Ui.PickFolderAsync("Choose where to put the workspace folder") is { } folder) await OpenAsync(folder);
    }

    async Task OpenAsync(string parent)
    {
        var target = Selected!;
        await RunAsync(async () =>
        {
            // Already cloned here before? Just open it.
            var existing = settings.ServerWorkspaces.FirstOrDefault(p => p.Value == target.Id && File.Exists(Path.Combine(p.Key, WorkspaceStore.WorkspaceFile))).Key;
            var root = existing ?? FreeFolder(parent, target.Name);
            if (existing is null)
            {
                var credentials = await session.GitCredentialsAsync();
                var url = Client.GitUrl(target.Id).ToString();
                var author = session.Author;
                await Task.Run(() =>
                {
                    var git = GitSync.Clone(url, root, credentials);
                    if (File.Exists(Path.Combine(root, WorkspaceStore.WorkspaceFile))) return;
                    // Never-published server workspace: create the layout and push it.
                    WorkspaceStore.Create(root, target.Name);
                    git.CommitAll("Create workspace", author);
                    if (target.Role >= WorkspaceRole.Editor) git.Sync(author, credentials);
                });
                Link(root, target.Id);
            }
            await main.OpenWorkspaceAsync(root);
            CloseRequested?.Invoke();
        });
    }

    bool CanCreate() => NewName.Trim().Length > 0 && !IsBusy;

    /// <summary>Creates the server workspace and a fresh local one next to the other cloned workspaces, then pushes it.</summary>
    [RelayCommand(CanExecute = nameof(CanCreate))]
    Task Create() => RunAsync(async () =>
    {
        var name = NewName.Trim();
        var dto = await Client.CreateWorkspaceAsync(name);
        var root = FreeFolder(DefaultParent, name);
        var credentials = await session.GitCredentialsAsync();
        var url = Client.GitUrl(dto.Id).ToString();
        var author = session.Author;
        await Task.Run(() =>
        {
            WorkspaceStore.Create(root, name);
            var git = GitSync.Init(root, author);
            git.SetRemote(url);
            git.Sync(author, credentials);
        });
        Link(root, dto.Id);
        NewName = "";
        await main.OpenWorkspaceAsync(root);
        CloseRequested?.Invoke();
    });

    bool CanPublish() => main.Workspace is { HasRemote: false, Git: not null } && !IsBusy;

    /// <summary>Creates a server workspace for the open local workspace, points origin at it and pushes; its open local pull requests follow.</summary>
    [RelayCommand(CanExecute = nameof(CanPublish))]
    Task PublishCurrent() => RunAsync(async () =>
    {
        var ws = main.Workspace!;
        var dto = await Client.CreateWorkspaceAsync(ws.Name);
        var url = Client.GitUrl(dto.Id).ToString();
        await ws.RunGitAsync(g => { g.SetRemote(url); return true; });
        Link(ws.Workspace.Root, dto.Id);
        ws.HasRemote = true;
        await ws.SyncCoreAsync(quiet: true);
        Message = ws.SyncStatus;
        if (await ServerPullRequestSource.UploadLocalAsync(ws, Client, dto.Id, session) is > 0 and var uploaded)
            Message += $" {uploaded} pull request(s) uploaded.";
        await LoadAsync();
    });

    bool CanRedeem() => InviteCode.Trim().Length > 0 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRedeem))]
    Task Redeem() => RunAsync(async () =>
    {
        var dto = await Client.RedeemInviteAsync(InviteCode.Trim());
        InviteCode = "";
        await LoadAsync();
        Selected = Workspaces.FirstOrDefault(w => w.Id == dto.Id);
        Message = $"Joined \"{dto.Name}\" as {dto.Role}. Open it to get a local copy.";
    });

    [RelayCommand(CanExecute = nameof(HasSelection))]
    async Task Leave()
    {
        var target = Selected!;
        if (session.Me is not { } me
            || !await Ui.ConfirmAsync("Leave workspace", $"Leave \"{target.Name}\"? Your local copy stays on disk.", "Leave", danger: true))
            return;
        await RunAsync(async () =>
        {
            await Client.RemoveMemberAsync(target.Id, me.Id);
            await LoadAsync();
        });
    }

    // ---- Owners: members and invites ----

    async Task<bool> ChangeRoleAsync(MemberRow member, WorkspaceRole role)
    {
        var ok = false;
        await RunAsync(async () =>
        {
            await Client.SetMemberRoleAsync(Selected!.Id, member.UserId, role);
            ok = true;
        });
        return ok;
    }

    [RelayCommand]
    async Task RemoveMember(MemberRow? member)
    {
        if (member is null || Selected is not { } ws
            || !await Ui.ConfirmAsync("Remove member", $"Remove {member.Email} from \"{ws.Name}\"?", "Remove", danger: true))
            return;
        await RunAsync(async () =>
        {
            await Client.RemoveMemberAsync(ws.Id, member.UserId);
            Members.Remove(member);
        });
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    Task CreateInvite() => RunAsync(async () =>
    {
        var invite = await Client.CreateInviteAsync(Selected!.Id, NewInviteRole);
        Invites.Insert(0, invite);
        LastInviteCode = invite.Code;
    });

    [RelayCommand]
    Task RevokeInvite(InviteDto? invite) => invite is null || Selected is not { } ws ? Task.CompletedTask : RunAsync(async () =>
    {
        await Client.RevokeInviteAsync(ws.Id, invite.Code);
        Invites.Remove(invite);
    });

    [RelayCommand]
    static Task Copy(string? text) => string.IsNullOrEmpty(text) ? Task.CompletedTask : Ui.CopyTextAsync(text);

    // ---- Plumbing ----

    void Link(string root, Guid id)
    {
        settings.ServerWorkspaces[Path.GetFullPath(root)] = id;
        settings.Save();
    }

    static string FreeFolder(string parent, string name)
    {
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        if (safe.Length == 0) safe = "workspace";
        var path = Path.Combine(parent, safe);
        for (var n = 2; Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any(); n++)
            path = Path.Combine(parent, $"{safe} ({n})");
        return path;
    }

    async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        Message = "";
        try { await action(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or LibGit2SharpException
                                       or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
            foreach (var c in new IRelayCommand[] { OpenCommand, OpenInFolderCommand, CreateCommand, PublishCurrentCommand, RedeemCommand, LeaveCommand, CreateInviteCommand })
                c.NotifyCanExecuteChanged();
        }
    }
}

/// <summary>A member row whose role ComboBox applies the change on the server (reverting if that fails).</summary>
public sealed partial class MemberRow(MemberDto dto, Func<MemberRow, WorkspaceRole, Task<bool>> changeRole) : ObservableObject
{
    bool _reverting;

    public string UserId => dto.UserId;
    public string Email => dto.Email;
    public string? DisplayName => dto.DisplayName;

    [ObservableProperty] public partial WorkspaceRole Role { get; set; } = dto.Role;

    async partial void OnRoleChanged(WorkspaceRole oldValue, WorkspaceRole newValue)
    {
        if (_reverting || await changeRole(this, newValue)) return;
        _reverting = true;
        Role = oldValue;
        _reverting = false;
    }
}
