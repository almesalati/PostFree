using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

public sealed record PveUserRow(PveUser User, string Factors = "")
{
    public bool HasFactors => Factors.Length > 0;
    public string Name => User.UserId;
    public string Detail => string.Join(" · ", new[] { $"{User.FirstName} {User.LastName}".Trim(), User.Email, User.Comment }.Where(x => !string.IsNullOrWhiteSpace(x)));
    public string Groups => User.Groups.Count == 0 ? "" : string.Join(", ", User.Groups);
    public string Expires => User.Expire is { } t ? $"until {t.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)}" : "";
    public string Tokens => User.Tokens.Count switch { 0 => "", 1 => "1 token", var n => $"{n} tokens" };
    public bool IsDisabled => !User.Enabled;
}

public sealed record PveTokenRow(string UserId, PveToken Token)
{
    public string Name => $"{UserId}!{Token.TokenId}";
    public string Detail => string.Join(" · ", new[] { Token.PrivilegeSeparated ? "its own permissions" : "the user's permissions", Token.Comment,
        Token.Expire is { } t ? $"until {t.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)}" : null }.Where(x => !string.IsNullOrWhiteSpace(x)));
}

public sealed record PveUserGroupRow(PveUserGroup Group)
{
    public string Name => Group.GroupId;
    public string Members => Group.Users.Count == 0 ? "no members" : string.Join(", ", Group.Users);
    public string Comment => Group.Comment ?? "";
}

public sealed record PveRoleRow(PveRole Role)
{
    public string Name => Role.RoleId;
    public string Privileges => string.Join(", ", Role.Privileges);
    public bool BuiltIn => Role.BuiltIn;
}

public sealed record PvePermissionRow(PvePermission Permission)
{
    public string Path => Permission.Path;
    public string Who => $"{Permission.Kind}: {Permission.Who}";
    public string Role => Permission.Role + (Permission.Propagate ? "" : " · this path only");
}

public sealed record PvePoolRow(PvePool Pool, string Members)
{
    public string Name => Pool.PoolId;
    public string Comment => Pool.Comment ?? "";
}

/// <summary>
/// The Datacenter tab's access control: Users (add, edit, password, enable or disable, remove; each user's API tokens, whose secret
/// shows once and goes to the clipboard), Groups, Roles (custom ones from Proxmox's privileges), Permissions (a role on a path for a
/// user, group or token) and Pools (guests grouped for permissions and backups).
/// </summary>
public sealed partial class PveClusterTabViewModel
{
    public const int UsersTab = 2, GroupsTab = 3, RolesTab = 4, PermissionsTab = 5, PoolsTab = 6;
    readonly HashSet<int> _accessLoaded = [];

    [ObservableProperty] public partial IReadOnlyList<PveUserRow> Users { get; private set; } = [];
    [ObservableProperty] public partial PveUserRow? SelectedUser { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveTokenRow> Tokens { get; private set; } = [];
    [ObservableProperty] public partial PveTokenRow? SelectedToken { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveUserGroupRow> UserGroups { get; private set; } = [];
    [ObservableProperty] public partial PveUserGroupRow? SelectedUserGroup { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveRoleRow> Roles { get; private set; } = [];
    [ObservableProperty] public partial PveRoleRow? SelectedRole { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PvePermissionRow> Permissions { get; private set; } = [];
    [ObservableProperty] public partial PvePermissionRow? SelectedPermission { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PvePoolRow> Pools { get; private set; } = [];
    [ObservableProperty] public partial PvePoolRow? SelectedPool { get; set; }

    partial void OnSelectedUserChanged(PveUserRow? value) => Tokens = value is null ? [] : [.. value.User.Tokens.Select(t => new PveTokenRow(value.User.UserId, t))];

    async Task RefreshAccessAsync(PveClient client, PveSession s, bool all)
    {
        if (all) _accessLoaded.Clear();
        if (SubTab is < UsersTab or > PoolsTab || !_accessLoaded.Add(SubTab)) return;
        switch (SubTab)
        {
            case UsersTab:
                var user = SelectedUser?.Name;
                var users = await client.UsersAsync(CancellationToken.None);
                await ReadTfaAsync(client);
                Users = [.. users.Select(u => new PveUserRow(u, FactorsOf(u.UserId)))];
                SelectedUser = Users.FirstOrDefault(u => u.Name == user);
                break;
            case GroupsTab:
                UserGroups = [.. (await client.UserGroupsAsync(CancellationToken.None)).Select(g => new PveUserGroupRow(g))];
                break;
            case RolesTab:
                Roles = [.. (await client.RolesAsync(CancellationToken.None)).Select(r => new PveRoleRow(r))];
                break;
            case PermissionsTab:
                Permissions = [.. (await client.PermissionsAsync(CancellationToken.None)).Select(p => new PvePermissionRow(p))];
                break;
            case PoolsTab:
                var members = s.Guests.Where(g => g.Pool is not null).ToLookup(g => g.Pool!);
                Pools = [.. (await client.PoolsAsync(CancellationToken.None)).Select(p => new PvePoolRow(p,
                    members[p.PoolId].Any() ? string.Join(", ", members[p.PoolId].OrderBy(g => g.VmId).Select(g => $"{g.Name} ({g.VmId})")) : "no guests"))];
                break;
        }
    }

    /// <summary>A read for a form; null after an alert when it fails.</summary>
    async Task<T?> ReadAsync<T>(string what, Func<PveClient, Task<T>> read) where T : class
    {
        if (Session is not { } s) return null;
        try { return await read(Proxmox.Client(s)); }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync(what, ex.Message);
            return null;
        }
    }

    Task<bool> AccessAsync(string what, Func<PveClient, CancellationToken, Task> call) => RunAsync(null, "", what, async (client, ct) =>
    {
        await call(client, ct);
        return null;
    });

    static string? Expire(string text) => text.Trim().Length == 0 || DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
        ? null : "Expires: a date such as 2027-12-31, or blank for never.";

    /// <summary>"2027-12-31" as Proxmox's expiry (the end of that day, local time); "0" for never.</summary>
    static string ExpireValue(string text) => DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d)
        ? new DateTimeOffset(d.AddDays(1).AddSeconds(-1)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) : "0";

    static string ExpireText(DateTimeOffset? t) => t?.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

    [GeneratedRegex(@"^[^\s:/@!]{1,60}$")]
    private static partial Regex AccessName();

    // ---- Users ----

    const string Realm = "Realm", UserName = "User name", Password = "Password", Repeat = "Repeat", First = "First name", Last = "Last name", Email = "Email",
        UserGroups_ = "Groups", Expires = "Expires", UserEnabled = "Enabled", UserComment = "Comment";

    IEnumerable<BrokerField> UserFields(PveUser? u, IReadOnlyList<string> groups) =>
    [
        BrokerField.Text(First, u?.FirstName ?? ""),
        BrokerField.Text(Last, u?.LastName ?? ""),
        BrokerField.Text(Email, u?.Email ?? "", "ops@example.com"),
        BrokerField.Text(UserGroups_, string.Join(", ", u?.Groups ?? []), "admins", groups.Count == 0 ? "None yet: add them in Groups" : $"Separated by commas, from: {string.Join(", ", groups)}"),
        BrokerField.Text(Expires, ExpireText(u?.Expire), "2027-12-31", "Blank: never"),
        BrokerField.Check(UserEnabled, u?.Enabled ?? true),
        BrokerField.Text(UserComment, u?.Comment ?? ""),
    ];

    static string? CheckGroups(BrokerFormViewModel f, IReadOnlyList<string> groups) =>
        Split(f.Value(UserGroups_)).FirstOrDefault(g => !groups.Contains(g)) is { } bad ? $"There is no group {bad}." : Expire(f.Value(Expires));

    static string[] Split(string text) => text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries);

    Dictionary<string, string> UserValues(BrokerFormViewModel f) => new()
    {
        ["firstname"] = f.Value(First).Trim(), ["lastname"] = f.Value(Last).Trim(), ["email"] = f.Value(Email).Trim(), ["groups"] = string.Join(',', Split(f.Value(UserGroups_))),
        ["expire"] = ExpireValue(f.Value(Expires)), ["enable"] = f.Checked(UserEnabled) ? "1" : "0", ["comment"] = f.Value(UserComment).Trim(),
    };

    [RelayCommand]
    async Task AddUser()
    {
        if (await ReadAsync("Add user", c => c.RealmsAsync(CancellationToken.None)) is not { } realms
            || await ReadAsync("Add user", c => c.UserGroupsAsync(CancellationToken.None)) is not { } groupList) return;
        var groups = groupList.Select(g => g.GroupId).ToList();
        string[] realmNames = [.. realms.Select(r => $"{r.Realm} ({r.Comment ?? r.Type})")];
        var pveRealm = realmNames.FirstOrDefault(r => r.StartsWith("pve ", StringComparison.Ordinal)) ?? realmNames.FirstOrDefault() ?? "pve";
        var form = new BrokerFormViewModel("Add user", "Add", "pve: a user Proxmox keeps (with the password here); pam: a Linux user that must exist on every node (set its password there).")
        {
            BrokerField.Choice(Realm, realmNames.Length == 0 ? ["pve"] : realmNames, pveRealm),
            BrokerField.Text(UserName, "", "alice"),
            BrokerField.Password(Password, "", "For the pve realm"),
            BrokerField.Password(Repeat, ""),
        };
        foreach (var field in UserFields(null, groups)) form.Add(field);
        string RealmId(BrokerFormViewModel f) => f.Value(Realm).Split(' ')[0];
        form.Validate = f => !AccessName().IsMatch(f.Value(UserName).Trim()) ? "User name: no spaces, :, /, @ or !."
            : RealmId(f) == "pve" && f.Value(Password).Length < 8 ? "A pve user needs a password of at least 8 characters."
            : f.Value(Password) != f.Value(Repeat) ? "The two passwords differ." : CheckGroups(f, groups);
        if (await Ui.ShowDialogAsync(form) != true) return;
        var values = UserValues(form).Where(kv => kv.Value.Length > 0 && !(kv.Key == "expire" && kv.Value == "0")).ToDictionary();
        values["userid"] = $"{form.Value(UserName).Trim()}@{RealmId(form)}";
        if (form.Value(Password).Length > 0) values["password"] = form.Value(Password);
        form[Password].Value = form[Repeat].Value = "";
        await AccessAsync($"Add user {values["userid"]}", (client, ct) => client.CreateUserAsync(values, ct));
    }

    [RelayCommand]
    async Task EditUser(PveUserRow? row)
    {
        if ((row ?? SelectedUser) is not { } r || await ReadAsync("Edit user", c => c.UserGroupsAsync(CancellationToken.None)) is not { } groupList) return;
        var groups = groupList.Select(g => g.GroupId).ToList();
        var form = new BrokerFormViewModel($"User {r.Name}", "Save");
        foreach (var field in UserFields(r.User, groups)) form.Add(field);
        form.Validate = f => CheckGroups(f, groups);
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> was = new()
        {
            ["firstname"] = r.User.FirstName ?? "", ["lastname"] = r.User.LastName ?? "", ["email"] = r.User.Email ?? "", ["groups"] = string.Join(',', r.User.Groups),
            ["expire"] = r.User.Expire?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) ?? "0", ["enable"] = r.User.Enabled ? "1" : "0", ["comment"] = r.User.Comment ?? "",
        };
        var want = UserValues(form);
        if (form.Value(Expires).Trim() == ExpireText(r.User.Expire)) want["expire"] = was["expire"];
        var changed = want.Where(kv => kv.Value != was[kv.Key]).ToDictionary();
        if (changed.Count > 0) await AccessAsync($"User {r.Name}", (client, ct) => client.UpdateUserAsync(r.Name, changed, ct));
    }

    [RelayCommand]
    async Task SetUserPassword(PveUserRow? row)
    {
        if ((row ?? SelectedUser) is not { } r) return;
        if (r.User.Realm is not ("pve" or "pam"))
        {
            _ = Ui.AlertAsync("Password", $"{r.Name} signs in through the {r.User.Realm} realm: its password is kept there.");
            return;
        }
        var form = new BrokerFormViewModel($"Password of {r.Name}", "Set", r.User.Realm == "pam" ? "A pam user's password is the Linux password on the node you are connected to." : null)
        {
            BrokerField.Password(Password, ""),
            BrokerField.Password(Repeat, ""),
            BrokerField.Password("Your password", "", "Recent Proxmox versions ask for the signed-in user's own password to confirm"),
        };
        form.Validate = f => f.Value(Password).Length < 8 ? "At least 8 characters." : f.Value(Password) != f.Value(Repeat) ? "The two passwords differ." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (password, confirm) = (form.Value(Password), form.Value("Your password"));
        foreach (var field in form.Fields) field.Value = "";
        await AccessAsync($"Password of {r.Name}", (client, ct) => client.SetPasswordAsync(r.Name, password, confirm, ct));
    }

    [RelayCommand]
    Task ToggleUser(PveUserRow? row) => (row ?? SelectedUser) is { } r
        ? AccessAsync($"{(r.IsDisabled ? "Enable" : "Disable")} {r.Name}", (client, ct) => client.UpdateUserAsync(r.Name, new Dictionary<string, string> { ["enable"] = r.IsDisabled ? "1" : "0" }, ct))
        : Task.CompletedTask;

    [RelayCommand]
    async Task RemoveUser(PveUserRow? row)
    {
        if ((row ?? SelectedUser) is not { } r) return;
        if (r.Name == "root@pam")
        {
            _ = Ui.AlertAsync("Remove user", "root@pam can't be removed.");
            return;
        }
        if (!await Ui.ConfirmAsync("Remove user", $"Remove {r.Name}{(r.User.Tokens.Count > 0 ? $" and its {r.User.Tokens.Count} API token(s)" : "")}? Its permissions go with it.", "Remove", danger: true)) return;
        await AccessAsync($"Remove user {r.Name}", (client, ct) => client.DeleteUserAsync(r.Name, ct));
    }

    [RelayCommand]
    async Task AddToken()
    {
        if (SelectedUser is not { } u) return;
        var form = new BrokerFormViewModel($"API token for {u.Name}", "Add", "Proxmox shows the token's secret only once: it goes to your clipboard.")
        {
            BrokerField.Text("Token ID", "", "ci"),
            BrokerField.Text(UserComment, ""),
            BrokerField.Text(Expires, "", "2027-12-31", "Blank: never"),
            BrokerField.Check("Privilege separation", true, "On: the token has only the permissions you grant it (Permissions); off: all of the user's"),
        };
        form.Validate = f => !AccessName().IsMatch(f.Value("Token ID").Trim()) ? "Token ID: letters, digits, - and _."
            : u.User.Tokens.Any(t => t.TokenId == f.Value("Token ID").Trim()) ? "The user has a token with that ID." : Expire(f.Value(Expires));
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (id, comment, separated) = (form.Value("Token ID").Trim(), form.Value(UserComment).Trim(), form.Checked("Privilege separation"));
        DateTimeOffset? expire = form.Value(Expires).Trim().Length > 0 ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(ExpireValue(form.Value(Expires)), CultureInfo.InvariantCulture)) : null;
        (string FullId, string Secret)? made = null;
        await AccessAsync($"API token {u.Name}!{id}", async (client, ct) => made = await client.CreateTokenAsync(u.Name, id, comment, expire, separated, ct));
        if (made is not { } t) return;
        await Ui.CopyTextAsync(t.Secret);
        await Ui.AlertAsync("API token", $"{t.FullId}\n{t.Secret}\n\nThe secret is on your clipboard. Proxmox won't show it again: keep it now (a Proxmox connection here takes it as its token secret).");
    }

    [RelayCommand]
    async Task RemoveToken(PveTokenRow? row)
    {
        if ((row ?? SelectedToken) is not { } t) return;
        if (!await Ui.ConfirmAsync("Remove API token", $"Remove {t.Name}? Whatever uses it can't sign in any more.", "Remove", danger: true)) return;
        await AccessAsync($"Remove API token {t.Name}", (client, ct) => client.DeleteTokenAsync(t.UserId, t.Token.TokenId, ct));
    }

    // ---- Groups ----

    [RelayCommand]
    async Task AddUserGroup()
    {
        var form = new BrokerFormViewModel("Add group", "Add", "Add users to it in their settings (Users > Edit).")
        {
            BrokerField.Text("Name", "", "admins"),
            BrokerField.Text(UserComment, ""),
        };
        form.Validate = f => AccessName().IsMatch(f.Value("Name").Trim()) ? null : "Name: no spaces, :, /, @ or !.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (name, comment) = (form.Value("Name").Trim(), form.Value(UserComment).Trim());
        await AccessAsync($"Add group {name}", (client, ct) => client.CreateUserGroupAsync(name, comment, ct));
    }

    [RelayCommand]
    async Task EditUserGroup(PveUserGroupRow? row)
    {
        if ((row ?? SelectedUserGroup) is not { } g || await Ui.InputAsync($"Group {g.Name}", "What the group is for.", "", g.Comment, "Save") is not { } comment || comment.Trim() == g.Comment) return;
        await AccessAsync($"Group {g.Name}", (client, ct) => client.UpdateUserGroupAsync(g.Name, comment.Trim(), ct));
    }

    [RelayCommand]
    async Task RemoveUserGroup(PveUserGroupRow? row)
    {
        if ((row ?? SelectedUserGroup) is not { } g) return;
        if (!await Ui.ConfirmAsync("Remove group", $"Remove the group {g.Name}? Its users stay; the permissions given to the group go.", "Remove", danger: true)) return;
        await AccessAsync($"Remove group {g.Name}", (client, ct) => client.DeleteUserGroupAsync(g.Name, ct));
    }

    // ---- Roles ----

    [RelayCommand]
    Task AddRole() => RoleFormAsync(null);

    [RelayCommand]
    Task EditRole(PveRoleRow? row)
    {
        if ((row ?? SelectedRole) is not { } r) return Task.CompletedTask;
        if (r.BuiltIn)
        {
            _ = Ui.AlertAsync("Edit role", $"{r.Name} is one of Proxmox's own roles and can't change: add a role with the privileges you need.");
            return Task.CompletedTask;
        }
        return RoleFormAsync(r.Role);
    }

    async Task RoleFormAsync(PveRole? was)
    {
        if (await ReadAsync("Role", c => c.RolesAsync(CancellationToken.None)) is not { } roles) return;
        // Administrator holds every privilege there is.
        var known = roles.FirstOrDefault(r => r.RoleId == "Administrator")?.Privileges ?? [];
        var form = new BrokerFormViewModel(was is null ? "Add role" : $"Role {was.RoleId}", was is null ? "Add" : "Save");
        if (was is null) form.Add(BrokerField.Text("Name", "", "Monitor"));
        form.Add(BrokerField.Multiline("Privileges", string.Join("\n", was?.Privileges ?? []), "VM.Audit", known.Count == 0 ? "One per line" : $"One per line, from: {string.Join(", ", known)}"));
        form.Validate = f => was is null && !AccessName().IsMatch(f.Value("Name").Trim()) ? "Name: no spaces, :, /, @ or !."
            : Split(f.Value("Privileges").Replace('\n', ' ')) is var privs && privs.Length == 0 ? "Name at least one privilege."
            : known.Count > 0 && privs.FirstOrDefault(p => !known.Contains(p)) is { } bad ? $"Proxmox has no privilege {bad}." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var privileges = Split(form.Value("Privileges").Replace('\n', ' ')).Distinct().ToList();
        if (was is null)
        {
            var name = form.Value("Name").Trim();
            await AccessAsync($"Add role {name}", (client, ct) => client.CreateRoleAsync(name, privileges, ct));
        }
        else await AccessAsync($"Role {was.RoleId}", (client, ct) => client.UpdateRoleAsync(was.RoleId, privileges, ct));
    }

    [RelayCommand]
    async Task RemoveRole(PveRoleRow? row)
    {
        if ((row ?? SelectedRole) is not { BuiltIn: false } r) return;
        if (!await Ui.ConfirmAsync("Remove role", $"Remove the role {r.Name}? Permissions that give it go too.", "Remove", danger: true)) return;
        await AccessAsync($"Remove role {r.Name}", (client, ct) => client.DeleteRoleAsync(r.Name, ct));
    }

    // ---- Permissions ----

    [RelayCommand]
    async Task AddPermission()
    {
        if (await ReadAsync("Add permission", c => c.UsersAsync(CancellationToken.None)) is not { } users
            || await ReadAsync("Add permission", c => c.UserGroupsAsync(CancellationToken.None)) is not { } groups
            || await ReadAsync("Add permission", c => c.RolesAsync(CancellationToken.None)) is not { } roles) return;
        string[] who = [.. groups.Select(g => $"group: {g.GroupId}"), .. users.Select(u => $"user: {u.UserId}"), .. users.SelectMany(u => u.Tokens.Select(t => $"token: {u.UserId}!{t.TokenId}"))];
        var form = new BrokerFormViewModel("Add permission", "Add", "Gives a role on a path: / is everything; /vms/100 a guest; /storage/local a storage; /pool/web a pool's guests; /nodes/pve a node.")
        {
            BrokerField.Text("Path", "/", "/vms/100", mono: true),
            BrokerField.Choice("For", who, help: "A group is easiest to keep up; a token with privilege separation needs its own"),
            BrokerField.Choice("Role", [.. roles.Select(r => r.RoleId)], roles.Any(r => r.RoleId == "PVEVMUser") ? "PVEVMUser" : null),
            BrokerField.Check("Propagate", true, "Also to what is under the path"),
        };
        form.Validate = f => !f.Value("Path").Trim().StartsWith('/') ? "The path starts with /." : f.Value("For").Length == 0 ? "Pick who it is for." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (kind, name) = (form.Value("For").Split(": ", 2)[0], form.Value("For").Split(": ", 2)[1]);
        var (path, role, propagate) = (form.Value("Path").Trim(), form.Value("Role"), form.Checked("Propagate"));
        await AccessAsync($"Give {role} on {path} to {name}", (client, ct) => client.SetPermissionAsync(path, kind, name, role, propagate, false, ct));
    }

    [RelayCommand]
    async Task RemovePermission(PvePermissionRow? row)
    {
        if ((row ?? SelectedPermission) is not { } r) return;
        var p = r.Permission;
        if (!await Ui.ConfirmAsync("Remove permission", $"Take {p.Role} on {p.Path} from {p.Who}?", "Remove", danger: true)) return;
        await AccessAsync($"Take {p.Role} on {p.Path} from {p.Who}", (client, ct) => client.SetPermissionAsync(p.Path, p.Kind, p.Who, p.Role, p.Propagate, true, ct));
    }

    // ---- Pools ----

    [RelayCommand]
    async Task AddPool()
    {
        var form = new BrokerFormViewModel("Add pool", "Add", "A pool groups guests and storages: give permissions on /pool/<name>, or back it up as a whole.")
        {
            BrokerField.Text("Name", "", "web"),
            BrokerField.Text(UserComment, ""),
        };
        form.Validate = f => AccessName().IsMatch(f.Value("Name").Trim()) ? null : "Name: no spaces, :, /, @ or !.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (name, comment) = (form.Value("Name").Trim(), form.Value(UserComment).Trim());
        await AccessAsync($"Add pool {name}", (client, ct) => client.CreatePoolAsync(name, comment, ct));
    }

    /// <summary>Puts guests and storages in the pool, or (<paramref name="mode"/> "remove") takes them out.</summary>
    [RelayCommand]
    async Task PoolMembers(string? mode)
    {
        if (SelectedPool is not { } p) return;
        var remove = mode == "remove";
        var form = new BrokerFormViewModel(remove ? $"Take out of {p.Name}" : $"Add to {p.Name}", remove ? "Take out" : "Add", $"In it now: {p.Members}.")
        {
            BrokerField.Text("Guest ids", "", "100 101"),
            BrokerField.Text("Storages", "", "local-lvm"),
        };
        form.Validate = f => PveBackupJobs.ParseIds(f.Value("Guest ids")) is not { } ids ? "Guest ids: numbers from 100."
            : ids.Count == 0 && Split(f.Value("Storages")).Length == 0 ? "Name a guest or a storage." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (ids, storages) = (PveBackupJobs.ParseIds(form.Value("Guest ids"))!, Split(form.Value("Storages")));
        var version = Session is { } s ? await Proxmox.VersionAsync(s) : null;
        await AccessAsync($"{(remove ? "Take out of" : "Add to")} pool {p.Name}", (client, ct) => client.UpdatePoolAsync(p.Name, ct, vmIds: ids, storages: storages, remove: remove, version: version));
    }

    [RelayCommand]
    async Task EditPool(PvePoolRow? row)
    {
        if ((row ?? SelectedPool) is not { } p || await Ui.InputAsync($"Pool {p.Name}", "What the pool is for.", "", p.Comment, "Save") is not { } comment || comment.Trim() == p.Comment) return;
        var version = Session is { } s ? await Proxmox.VersionAsync(s) : null;
        await AccessAsync($"Pool {p.Name}", (client, ct) => client.UpdatePoolAsync(p.Name, ct, comment: comment.Trim(), version: version));
    }

    [RelayCommand]
    async Task RemovePool(PvePoolRow? row)
    {
        if ((row ?? SelectedPool) is not { } p) return;
        if (!await Ui.ConfirmAsync("Remove pool", $"Remove the pool {p.Name}? Take its guests and storages out first (Proxmox removes empty pools only).", "Remove", danger: true)) return;
        var version = Session is { } s ? await Proxmox.VersionAsync(s) : null;
        await AccessAsync($"Remove pool {p.Name}", (client, ct) => client.DeletePoolAsync(p.Name, ct, version));
    }
}
