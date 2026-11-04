using System.Collections.ObjectModel;
using System.Net.Http;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.AspNetCore.SignalR;
using PostFree.Core.Server;

namespace PostFree.Desktop.ViewModels;

public enum AdminSection { Overview, Users, Workspaces, Logs, Files, Settings }

/// <summary>The in-window sub-dialog of <see cref="ServerAdminViewModel"/>.</summary>
public enum AdminSheet { None, CreateUser, ResetPassword, DeleteWorkspace }

/// <summary>Busy flag and inline error of one admin section.</summary>
public sealed partial class AdminSectionState : ObservableObject
{
    [ObservableProperty] public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    public bool HasError => Error.Length > 0;
}

public sealed record AdminStatCard(string Label, string Value);

/// <summary>A user list row (reference identity, so the list keeps its selection when a row is replaced).</summary>
public sealed class AdminUserRow(AdminUserDto dto, bool isSelf)
{
    public AdminUserDto Dto => dto;
    public bool IsSelf => isSelf;
    public string Id => Dto.Id;
    public string Email => Dto.Email;
    public string Name => Dto.DisplayName ?? "";
    public bool IsAdmin => Dto.IsAdmin;
    public bool IsDisabled => Dto.IsDisabled;
    public string AdminText => Dto.IsAdmin ? "Admin" : "";
    public string StatusText => Dto.IsDisabled ? "Disabled" : "Active";
    public string LastSeenText => Dto.LastSeenAt is { } at ? at.ToLocalTime().ToString("g") : "Never";
    public int WorkspaceCount => Dto.WorkspaceCount;
    public string EmailLabel => IsSelf ? $"{Dto.Email} (you)" : Dto.Email;
}

public sealed class AdminWorkspaceRow(AdminWorkspaceDto dto)
{
    public AdminWorkspaceDto Dto => dto;
    public Guid Id => Dto.Id;
    public string Name => Dto.Name;
    public string OwnerEmail => Dto.OwnerEmail;
    public int MemberCount => Dto.MemberCount;
    public string SizeText => ServerAdminViewModel.FormatBytes(Dto.RepoSizeBytes);
    public string CreatedText => Dto.CreatedAt.ToLocalTime().ToString("d");
}

/// <summary>
/// Server administration for an admin account: overview stats, users, workspaces and their members, registration mode.
/// The server enforces the admin guards; the UI also refuses self-demote, self-disable and self-delete. Errors show inline per section.
/// </summary>
public sealed partial class ServerAdminViewModel(ServerSession session) : ObservableObject, ICloseable
{
    public const int PageSize = 50;
    const string PasswordChars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_=+?";

    readonly HashSet<AdminSection> _loaded = [];
    CancellationTokenSource? _searchDelay;
    int _usersSeq;
    bool _applyingSettings;

    PostFreeClient Client => session.Client ?? throw new InvalidOperationException("Sign in first.");

    public event Action? CloseRequested;

    public string ServerUrl => session.ServerUrl;
    public string SignedInAs => session.UserLabel;

    public AdminSectionState OverviewState { get; } = new();
    public AdminSectionState UsersState { get; } = new();
    public AdminSectionState WorkspacesState { get; } = new();
    public AdminSectionState MembersState { get; } = new();
    public AdminSectionState SettingsState { get; } = new();

    // ---- Navigation ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverview), nameof(IsUsers), nameof(IsWorkspaces), nameof(IsLogs), nameof(IsFiles), nameof(IsSettings))]
    public partial AdminSection Section { get; set; }

    public bool IsOverview => Section == AdminSection.Overview;
    public bool IsUsers => Section == AdminSection.Users;
    public bool IsWorkspaces => Section == AdminSection.Workspaces;
    public bool IsLogs => Section == AdminSection.Logs;
    public bool IsFiles => Section == AdminSection.Files;
    public bool IsSettings => Section == AdminSection.Settings;

    partial void OnSectionChanged(AdminSection value)
    {
        if (!_loaded.Contains(value)) _ = LoadSectionAsync(value);
        UpdatePolling();
    }

    /// <summary>Reloads the current section.</summary>
    [RelayCommand]
    Task Refresh() => LoadSectionAsync(Section);

    Task LoadSectionAsync(AdminSection section)
    {
        _loaded.Add(section);
        UpdatePolling();
        return section switch
        {
            AdminSection.Users => LoadUsersAsync(UsersSkip),
            AdminSection.Workspaces => LoadWorkspacesAsync(),
            AdminSection.Settings => LoadSettingsAsync(),
            AdminSection.Logs => LoadLogsAsync(),
            AdminSection.Files => LoadFolderAsync(FilesPath),
            _ => Task.WhenAll(LoadOverviewAsync(), LoadHealthAsync()),
        };
    }

    // ---- Overview ----

    public ObservableCollection<AdminStatCard> Stats { get; } = [];

    [ObservableProperty] public partial string ServerVersion { get; private set; } = "";
    [ObservableProperty] public partial string Uptime { get; private set; } = "";

    Task LoadOverviewAsync() => RunAsync(OverviewState, async () =>
    {
        var s = await Client.AdminStatsAsync();
        Stats.Clear();
        foreach (var card in new AdminStatCard[]
                 {
                     new("Users", s.Users.ToString()), new("Admins", s.Admins.ToString()), new("Disabled users", s.DisabledUsers.ToString()),
                     new("Workspaces", s.Workspaces.ToString()), new("Monitors", s.Monitors.ToString()), new("Public mocks", s.PublicMocks.ToString()),
                 })
            Stats.Add(card);
        ServerVersion = s.Version;
        Uptime = FormatUptime(DateTimeOffset.UtcNow - s.StartedAt);
    });

    // ---- Users ----

    public ObservableCollection<AdminUserRow> Users { get; } = [];

    [ObservableProperty] public partial string Search { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageText))]
    [NotifyCanExecuteChangedFor(nameof(PreviousPageCommand), nameof(NextPageCommand))]
    public partial int UsersSkip { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageText))]
    [NotifyCanExecuteChangedFor(nameof(PreviousPageCommand), nameof(NextPageCommand))]
    public partial int UsersTotal { get; private set; }

    public string PageText => UsersTotal == 0 ? "No users" : $"{UsersSkip + 1}–{Math.Min(UsersSkip + PageSize, UsersTotal)} of {UsersTotal}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedUser), nameof(AdminToggleText), nameof(DisableToggleText), nameof(SelfHint))]
    [NotifyCanExecuteChangedFor(nameof(SaveNameCommand), nameof(ToggleAdminCommand), nameof(ToggleDisabledCommand),
        nameof(ResetPasswordCommand), nameof(DeleteUserCommand))]
    public partial AdminUserRow? SelectedUser { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveNameCommand))]
    public partial string EditName { get; set; } = "";

    public bool HasSelectedUser => SelectedUser is not null;
    public string AdminToggleText => SelectedUser?.IsAdmin == true ? "Remove admin" : "Make admin";
    public string DisableToggleText => SelectedUser?.IsDisabled == true ? "Enable" : "Disable";
    public string SelfHint => SelectedUser?.IsSelf == true ? "This is your account: you can't remove your own admin role, disable or delete it." : "";

    partial void OnSelectedUserChanged(AdminUserRow? value) => EditName = value?.Name ?? "";

    /// <summary>Debounced: the list reloads 300 ms after the last keystroke.</summary>
    partial void OnSearchChanged(string value)
    {
        _searchDelay?.Cancel();
        _searchDelay?.Dispose();
        _searchDelay = new CancellationTokenSource();
        _ = SearchAfterDelayAsync(_searchDelay.Token);
    }

    async Task SearchAfterDelayAsync(CancellationToken ct)
    {
        try { await Task.Delay(300, ct); }
        catch (OperationCanceledException) { return; }
        await LoadUsersAsync(0);
    }

    bool HasPrevious() => UsersSkip > 0;
    bool HasNext() => UsersSkip + PageSize < UsersTotal;

    [RelayCommand(CanExecute = nameof(HasPrevious))]
    Task PreviousPage() => LoadUsersAsync(Math.Max(0, UsersSkip - PageSize));

    [RelayCommand(CanExecute = nameof(HasNext))]
    Task NextPage() => LoadUsersAsync(UsersSkip + PageSize);

    Task LoadUsersAsync(int skip)
    {
        var seq = ++_usersSeq;
        var search = Search.Trim();
        return RunAsync(UsersState, async () =>
        {
            var page = await Client.AdminListUsersAsync(search.Length == 0 ? null : search, skip, PageSize);
            if (seq != _usersSeq) return; // a newer search or page won
            var keep = SelectedUser?.Id;
            Users.Clear();
            foreach (var u in page.Items) Users.Add(Row(u));
            (UsersSkip, UsersTotal) = (skip, page.Total);
            SelectedUser = Users.FirstOrDefault(u => u.Id == keep);
        });
    }

    AdminUserRow Row(AdminUserDto dto) => new(dto, dto.Id == session.Me?.Id);

    /// <summary>Puts the server's updated user in place of the old row, keeping the selection.</summary>
    void Replace(AdminUserDto dto)
    {
        var index = Users.ToList().FindIndex(u => u.Id == dto.Id);
        var row = Row(dto);
        if (index >= 0) Users[index] = row;
        SelectedUser = row;
    }

    bool CanSaveName() => SelectedUser is { } u && EditName.Trim() != u.Name;

    [RelayCommand(CanExecute = nameof(CanSaveName))]
    Task SaveName()
    {
        var user = SelectedUser!;
        var name = EditName.Trim();
        return RunAsync(UsersState, async () => Replace(await Client.AdminUpdateUserAsync(user.Id, new(name, null, null))));
    }

    bool CanToggleAdmin() => SelectedUser is { } u && !(u.IsSelf && u.IsAdmin);

    [RelayCommand(CanExecute = nameof(CanToggleAdmin))]
    Task ToggleAdmin()
    {
        var user = SelectedUser!;
        return RunAsync(UsersState, async () => Replace(await Client.AdminUpdateUserAsync(user.Id, new(null, !user.IsAdmin, null))));
    }

    bool IsOtherUser() => SelectedUser is { IsSelf: false };

    [RelayCommand(CanExecute = nameof(IsOtherUser))]
    Task ToggleDisabled()
    {
        var user = SelectedUser!;
        return RunAsync(UsersState, async () => Replace(await Client.AdminUpdateUserAsync(user.Id, new(null, null, !user.IsDisabled))));
    }

    [RelayCommand(CanExecute = nameof(IsOtherUser))]
    async Task DeleteUser()
    {
        var user = SelectedUser!;
        if (!await Ui.ConfirmAsync("Delete user",
                $"Delete {user.Email}? They lose access to every workspace. Workspaces they own stay on the server.", "Delete", danger: true))
            return;
        await RunAsync(UsersState, async () =>
        {
            await Client.AdminDeleteUserAsync(user.Id);
            Users.Remove(user);
            UsersTotal = Math.Max(0, UsersTotal - 1);
            SelectedUser = null;
        });
    }

    [RelayCommand]
    void NewUser()
    {
        (SheetEmail, SheetName, SheetPassword, SheetIsAdmin) = ("", "", "", false);
        OpenSheet(AdminSheet.CreateUser);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedUser))]
    void ResetPassword()
    {
        SheetPassword = "";
        OpenSheet(AdminSheet.ResetPassword);
    }

    // ---- Workspaces ----

    public ObservableCollection<AdminWorkspaceRow> Workspaces { get; } = [];
    public ObservableCollection<MemberRow> Members { get; } = [];
    public static WorkspaceRole[] Roles => ServerWorkspacesViewModel.Roles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedWorkspace))]
    [NotifyCanExecuteChangedFor(nameof(AddMemberCommand), nameof(DeleteWorkspaceCommand), nameof(RunGcCommand))]
    public partial AdminWorkspaceRow? SelectedWorkspace { get; set; }

    public bool HasSelectedWorkspace => SelectedWorkspace is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddMemberCommand))]
    public partial string NewMemberEmail { get; set; } = "";

    [ObservableProperty] public partial WorkspaceRole NewMemberRole { get; set; } = WorkspaceRole.Editor;

    Task LoadWorkspacesAsync() => RunAsync(WorkspacesState, async () =>
    {
        var keep = SelectedWorkspace?.Id;
        var list = await Client.AdminListWorkspacesAsync();
        Workspaces.Clear();
        foreach (var w in list.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)) Workspaces.Add(new(w));
        SelectedWorkspace = Workspaces.FirstOrDefault(w => w.Id == keep) ?? Workspaces.FirstOrDefault();
    });

    async partial void OnSelectedWorkspaceChanged(AdminWorkspaceRow? value)
    {
        Members.Clear();
        MembersState.Error = "";
        Repo = null;
        if (value is null) return;
        await Task.WhenAll(LoadMembersAsync(value), LoadRepoAsync(value));
    }

    Task LoadMembersAsync(AdminWorkspaceRow workspace) => RunAsync(MembersState, async () =>
    {
        var members = await Client.AdminListMembersAsync(workspace.Id);
        if (SelectedWorkspace != workspace) return;
        Members.Clear();
        foreach (var m in members.OrderByDescending(m => m.Role).ThenBy(m => m.Email, StringComparer.OrdinalIgnoreCase))
            Members.Add(new MemberRow(m, ChangeRoleAsync));
    });

    async Task<bool> ChangeRoleAsync(MemberRow member, WorkspaceRole role)
    {
        if (SelectedWorkspace is not { } ws) return false;
        var ok = false;
        await RunAsync(MembersState, async () =>
        {
            await Client.AdminSetMemberRoleAsync(ws.Id, member.UserId, role);
            ok = true;
        });
        return ok;
    }

    bool CanAddMember() => SelectedWorkspace is not null && NewMemberEmail.Trim().Contains('@');

    [RelayCommand(CanExecute = nameof(CanAddMember))]
    Task AddMember()
    {
        var ws = SelectedWorkspace!;
        var email = NewMemberEmail.Trim();
        return RunAsync(MembersState, async () =>
        {
            await Client.AdminAddMemberAsync(ws.Id, email, NewMemberRole);
            NewMemberEmail = "";
            await RefreshWorkspaceAsync(ws);
        });
    }

    [RelayCommand]
    async Task RemoveMember(MemberRow? member)
    {
        if (member is null || SelectedWorkspace is not { } ws
            || !await Ui.ConfirmAsync("Remove member", $"Remove {member.Email} from \"{ws.Name}\"?", "Remove", danger: true))
            return;
        await RunAsync(MembersState, async () =>
        {
            await Client.AdminRemoveMemberAsync(ws.Id, member.UserId);
            await RefreshWorkspaceAsync(ws);
        });
    }

    /// <summary>Reloads the workspace list (member count) and the members of <paramref name="ws"/>.</summary>
    async Task RefreshWorkspaceAsync(AdminWorkspaceRow ws)
    {
        var dto = (await Client.AdminListWorkspacesAsync()).FirstOrDefault(w => w.Id == ws.Id);
        var index = Workspaces.IndexOf(ws);
        if (dto is null || index < 0)
        {
            await LoadMembersAsync(ws);
            return;
        }
        var row = new AdminWorkspaceRow(dto);
        Workspaces[index] = row;
        SelectedWorkspace = row; // reloads the members
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorkspace))]
    void DeleteWorkspace()
    {
        SheetConfirmText = "";
        OpenSheet(AdminSheet.DeleteWorkspace);
    }

    // ---- Settings ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpenRegistration), nameof(IsAdminOnlyRegistration))]
    public partial RegistrationMode Registration { get; private set; }

    public bool IsOpenRegistration
    {
        get => Registration == RegistrationMode.Open;
        set { if (value) _ = SetRegistrationAsync(RegistrationMode.Open); }
    }

    public bool IsAdminOnlyRegistration
    {
        get => Registration == RegistrationMode.AdminOnly;
        set { if (value) _ = SetRegistrationAsync(RegistrationMode.AdminOnly); }
    }

    Task LoadSettingsAsync() => RunAsync(SettingsState, async () => Registration = (await Client.AdminGetSettingsAsync()).Registration);

    async Task SetRegistrationAsync(RegistrationMode mode)
    {
        if (_applyingSettings || mode == Registration) return;
        _applyingSettings = true;
        var before = Registration;
        Registration = mode;
        await RunAsync(SettingsState, async () => Registration = (await Client.AdminSetSettingsAsync(new(mode))).Registration);
        if (SettingsState.HasError) Registration = before;
        _applyingSettings = false;
    }

    // ---- Sub-dialog (sheet) ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSheetOpen), nameof(IsCreateUserSheet), nameof(IsResetPasswordSheet), nameof(IsDeleteWorkspaceSheet),
        nameof(SheetTitle), nameof(SheetSubmitText), nameof(IsSheetForm), nameof(IsPasswordSheet))]
    [NotifyCanExecuteChangedFor(nameof(SubmitSheetCommand))]
    public partial AdminSheet Sheet { get; private set; }

    public bool IsSheetOpen => Sheet != AdminSheet.None;
    public bool IsCreateUserSheet => Sheet == AdminSheet.CreateUser && !HasResultPassword;
    public bool IsResetPasswordSheet => Sheet == AdminSheet.ResetPassword && !HasResultPassword;
    public bool IsDeleteWorkspaceSheet => Sheet == AdminSheet.DeleteWorkspace;
    /// <summary>A form is showing (not the one-time password result).</summary>
    public bool IsSheetForm => IsSheetOpen && !HasResultPassword;
    public bool IsPasswordSheet => IsCreateUserSheet || IsResetPasswordSheet;

    public string SheetTitle => Sheet switch
    {
        AdminSheet.CreateUser => HasResultPassword ? "User created" : "New user",
        AdminSheet.ResetPassword => HasResultPassword ? "Password reset" : $"Reset password for {SelectedUser?.Email}",
        AdminSheet.DeleteWorkspace => $"Delete workspace \"{SelectedWorkspace?.Name}\"",
        _ => "",
    };

    public string SheetSubmitText => HasResultPassword ? "Done" : Sheet switch
    {
        AdminSheet.CreateUser => "Create user",
        AdminSheet.ResetPassword => "Reset password",
        AdminSheet.DeleteWorkspace => "Delete workspace",
        _ => "OK",
    };

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitSheetCommand))]
    public partial string SheetEmail { get; set; } = "";

    [ObservableProperty] public partial string SheetName { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitSheetCommand))]
    public partial string SheetPassword { get; set; } = "";

    [ObservableProperty] public partial bool SheetIsAdmin { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitSheetCommand))]
    public partial string SheetConfirmText { get; set; } = "";

    [ObservableProperty] public partial bool SheetBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSheetError))]
    public partial string SheetError { get; private set; } = "";

    public bool HasSheetError => SheetError.Length > 0;

    /// <summary>The password just set, shown once with a copy button; cleared when the sheet closes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResultPassword), nameof(IsCreateUserSheet), nameof(IsResetPasswordSheet), nameof(IsPasswordSheet),
        nameof(IsSheetForm), nameof(SheetTitle), nameof(SheetSubmitText))]
    [NotifyCanExecuteChangedFor(nameof(SubmitSheetCommand))]
    public partial string ResultPassword { get; private set; } = "";

    public bool HasResultPassword => ResultPassword.Length > 0;

    void OpenSheet(AdminSheet sheet)
    {
        (SheetError, ResultPassword) = ("", "");
        Sheet = sheet;
    }

    [RelayCommand]
    void CancelSheet()
    {
        if (SheetBusy) return;
        Sheet = AdminSheet.None;
        (SheetPassword, ResultPassword, SheetConfirmText, SheetError) = ("", "", "", "");
    }

    [RelayCommand] void GeneratePassword() => SheetPassword = NewPassword();

    bool CanSubmitSheet() => !SheetBusy && (HasResultPassword || Sheet switch
    {
        AdminSheet.CreateUser => SheetEmail.Trim().Contains('@') && SheetPassword.Length > 0,
        AdminSheet.ResetPassword => SheetPassword.Length > 0,
        AdminSheet.DeleteWorkspace => SelectedWorkspace is { } ws && SheetConfirmText == ws.Name,
        _ => false,
    });

    /// <summary>Enter in the sheet: create / reset / delete, or close the one-time password result.</summary>
    [RelayCommand(CanExecute = nameof(CanSubmitSheet))]
    async Task SubmitSheet()
    {
        if (HasResultPassword) { CancelSheet(); return; }
        SheetBusy = true;
        SheetError = "";
        SubmitSheetCommand.NotifyCanExecuteChanged();
        try
        {
            switch (Sheet)
            {
                case AdminSheet.CreateUser:
                    var name = SheetName.Trim();
                    await Client.AdminCreateUserAsync(new(SheetEmail.Trim(), SheetPassword, name.Length == 0 ? null : name, SheetIsAdmin));
                    ResultPassword = SheetPassword;
                    _ = LoadUsersAsync(UsersSkip);
                    break;
                case AdminSheet.ResetPassword when SelectedUser is { } user:
                    await Client.AdminResetPasswordAsync(user.Id, SheetPassword);
                    ResultPassword = SheetPassword;
                    break;
                case AdminSheet.DeleteWorkspace when SelectedWorkspace is { } ws:
                    await Client.AdminDeleteWorkspaceAsync(ws.Id);
                    Workspaces.Remove(ws);
                    SelectedWorkspace = Workspaces.FirstOrDefault();
                    SheetBusy = false;
                    CancelSheet();
                    break;
            }
        }
        catch (Exception ex) when (IsServerError(ex))
        {
            SheetError = ex.Message;
        }
        finally
        {
            SheetBusy = false;
            SubmitSheetCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    static Task Copy(string? text) => string.IsNullOrEmpty(text) ? Task.CompletedTask : Ui.CopyTextAsync(text);

    /// <summary>The window closed: stops polling and the live log.</summary>
    public void OnClosed()
    {
        _closed = true;
        UpdatePolling();
        _ = StopLiveLogAsync();
    }

    /// <summary>Esc: closes the open sheet, else the window.</summary>
    [RelayCommand]
    void Close()
    {
        if (IsSheetOpen) CancelSheet();
        else CloseRequested?.Invoke();
    }

    // ---- Plumbing ----

    /// <summary>20 characters with upper, lower, digit and symbol (ASP.NET Identity's default policy); no look-alike characters.</summary>
    public static string NewPassword()
    {
        while (true)
        {
            var p = RandomNumberGenerator.GetString(PasswordChars, 20);
            if (p.Any(char.IsUpper) && p.Any(char.IsLower) && p.Any(char.IsDigit) && p.Any(c => !char.IsLetterOrDigit(c))) return p;
        }
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    static bool IsServerError(Exception ex) => ex is HubException || IsHttpError(ex);

    static bool IsHttpError(Exception ex) => ex is HttpRequestException or TaskCanceledException or InvalidOperationException;

    static async Task RunAsync(AdminSectionState state, Func<Task> action)
    {
        state.IsBusy = true;
        state.Error = "";
        try { await action(); }
        catch (Exception ex) when (IsServerError(ex))
        {
            state.Error = ex is TaskCanceledException ? "The server did not answer in time." : ex.Message;
        }
        finally { state.IsBusy = false; }
    }
}
