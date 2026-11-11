using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Proxmox;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A VM's Agent section, through the QEMU guest agent: what it tells (OS, kernel, host name, file systems, users, freeze state),
/// run a command, read or write a file, set a user's password, freeze and thaw the file systems, trim them. The output of the last
/// one shows under the buttons.
/// </summary>
public sealed partial class PveGuestTabViewModel
{
    [ObservableProperty] public partial IReadOnlyList<NetworkField> AgentFacts { get; private set; } = [];
    [ObservableProperty] public partial bool AgentEnabled { get; private set; }
    [ObservableProperty] public partial bool AgentRunning { get; private set; }
    [ObservableProperty] public partial bool IsAgentBusy { get; private set; }
    [ObservableProperty] public partial string AgentOutput { get; private set; } = "";

    CancellationTokenSource? _agentWait;

    /// <summary>VMs (not templates) have the agent.</summary>
    public bool IsVm => Row?.IsVm == true;

    public bool AgentOff => !AgentEnabled;

    partial void OnAgentEnabledChanged(bool value) => OnPropertyChanged(nameof(AgentOff));

    async Task RefreshAgentAsync(PveClient client, PveResource r)
    {
        AgentEnabled = Config is { } c && PveHardware.AgentEnabled(c.All);
        AgentRunning = AgentEnabled && r.Status == "running" && await client.AgentPingAsync(r.Guest, CancellationToken.None);
        if (!AgentRunning)
        {
            AgentFacts = [new("Guest agent", !AgentEnabled ? "off in the VM's config: turn it on (it applies once the VM is stopped and started)"
                : r.Status != "running" ? "the VM isn't running" : "not answering: install qemu-guest-agent in the guest and start it")];
            return;
        }
        var info = client.AgentInfoAsync(r.Guest, CancellationToken.None);
        var frozen = client.AgentCommandAsync(r.Guest, "fsfreeze-status", CancellationToken.None);
        var i = await info;
        List<NetworkField> facts = [new("Guest agent", "running")];
        if (i.Os is { } os) facts.Add(new("OS", os));
        if (i.Kernel is { } kernel) facts.Add(new("Kernel", kernel));
        if (i.HostName is { } host) facts.Add(new("Host name", host));
        if (i.Users is { } users) facts.Add(new("Signed in", users.Count == 0 ? "nobody" : string.Join(", ", users)));
        try { facts.Add(new("File systems", await frozen)); }
        catch (PveApiException) { }
        if (i.FileSystems.Count > 0)
            facts.Add(new("Mounted", string.Join("\n", i.FileSystems.Select(f => $"{f.Mount} ({f.Type}){(f.Total is > 0 ? $" {RabbitTables.Size(f.Used ?? 0)} of {RabbitTables.Size(f.Total.Value)}" : "")}"))));
        AgentFacts = facts;
    }

    /// <summary>One agent call: busy while it runs, its text in the output, an alert when it fails.</summary>
    async Task AgentAsync(string what, Func<PveClient, PveGuest, CancellationToken, Task<string>> call, bool refresh = false)
    {
        if (Row is not { } row || Session is not { } s || IsAgentBusy) return;
        IsAgentBusy = true;
        using var wait = _agentWait = new CancellationTokenSource();
        try { AgentOutput = await call(Proxmox.Client(s), row.Guest, wait.Token); }
        catch (OperationCanceledException) when (wait.IsCancellationRequested) { AgentOutput += "\n(stopped waiting: it may still run in the guest)"; }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex)) { _ = Ui.AlertAsync(what, ex.Message); }
        finally
        {
            _agentWait = null;
            IsAgentBusy = false;
        }
        if (refresh)
        {
            _agentStale = true;
            await RefreshCommand.ExecuteAsync(null);
        }
    }

    /// <summary>Stops waiting for a command (the command itself goes on in the guest).</summary>
    [RelayCommand]
    void StopWaiting() => _agentWait?.Cancel();

    [RelayCommand]
    async Task EnableAgent()
    {
        if (Row is not { } row || Config is null || AgentEnabled) return;
        if (!await Ui.ConfirmAsync("Turn on the guest agent", $"Turn on the QEMU guest agent of {row.Name}? It applies once the VM is stopped and started again (a reboot from inside isn't enough), and the guest needs qemu-guest-agent installed.", "Turn on")) return;
        await SetAsync($"Guest agent of {row.Name}", "agent", "1");
    }

    const string Shell = "Run with", Sh = "/bin/sh -c", Cmd = "cmd /c", PowerShell = "PowerShell", AsIs = "As is (split at spaces)";

    [RelayCommand]
    async Task RunInGuest()
    {
        if (Row is not { } row || !AgentRunning) return;
        var windows = Config?.Os == HostOs.Windows;
        var form = new BrokerFormViewModel($"Run a command in {row.Name}", "Run", "Through the guest agent, as the agent's user (root, SYSTEM on Windows). The output shows when the command ends.")
        {
            BrokerField.Text("Command", "", windows ? "Get-Service" : "uptime && df -h", mono: true),
            BrokerField.Choice(Shell, [Sh, PowerShell, Cmd, AsIs], windows ? PowerShell : Sh),
            BrokerField.Multiline("Input", "", help: "Optional: sent to its standard input"),
        };
        form.Validate = f => f.Value("Command").Trim().Length == 0 ? "Type a command." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var text = form.Value("Command").Trim();
        string[] command = form.Value(Shell) switch
        {
            Sh => ["/bin/sh", "-c", text],
            Cmd => ["cmd.exe", "/c", text],
            PowerShell => ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", text],
            _ => text.Split(' ', StringSplitOptions.RemoveEmptyEntries),
        };
        var input = form.Value("Input");
        AgentOutput = $"$ {text}\n(running…)";
        await AgentAsync("Run a command", async (client, guest, ct) =>
        {
            var r = await client.AgentExecAsync(guest, command, input, ct);
            var output = new StringBuilder($"$ {text}\n");
            if (r.Out.Length > 0) output.Append(r.Out.TrimEnd('\n')).Append('\n');
            if (r.Err.Length > 0) output.Append(r.Err.TrimEnd('\n')).Append('\n');
            if (r.Truncated) output.Append("(output cut by the agent)\n");
            output.Append(CultureInfo.InvariantCulture, $"exit code {r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?"}");
            return output.ToString();
        });
    }

    [RelayCommand]
    async Task ReadGuestFile()
    {
        if (Row is not { } row || !AgentRunning) return;
        if (await Ui.InputAsync($"Read a file of {row.Name}", "The file's full path inside the guest.", Config?.Os == HostOs.Windows ? @"C:\Windows\System32\drivers\etc\hosts" : "/etc/os-release", primary: "Read")
            is not { Length: > 0 } path) return;
        await AgentAsync("Read a file", async (client, guest, ct) =>
        {
            var (content, truncated) = await client.AgentReadFileAsync(guest, path.Trim(), ct);
            return $"== {path.Trim()} ==\n{content}{(truncated ? "\n(cut at 16 MiB by the agent)" : "")}";
        });
    }

    /// <summary>Proxmox's limit for a file written through the agent.</summary>
    const int MaxWrite = 60 * 1024;

    [RelayCommand]
    async Task WriteGuestFile()
    {
        if (Row is not { } row || !AgentRunning) return;
        var form = new BrokerFormViewModel($"Write a file in {row.Name}", "Write", "Replaces the file if it exists. At most 60 KiB.")
        {
            BrokerField.Text("Path", "", "/etc/motd", mono: true),
            BrokerField.Multiline("Content", ""),
        };
        form.Validate = f => f.Value("Path").Trim().Length == 0 ? "Give the file's full path."
            : Encoding.UTF8.GetByteCount(f.Value("Content")) > MaxWrite ? "Proxmox takes at most 60 KiB through the agent." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (path, content) = (form.Value("Path").Trim(), form.Value("Content"));
        await AgentAsync("Write a file", async (client, guest, ct) =>
        {
            await client.AgentWriteFileAsync(guest, path, content, ct);
            return $"Wrote {path} ({RabbitTables.Size(Encoding.UTF8.GetByteCount(content))}).";
        });
    }

    [RelayCommand]
    async Task SetGuestPassword()
    {
        if (Row is not { } row || !AgentRunning) return;
        var form = new BrokerFormViewModel($"Set a password in {row.Name}", "Set", "For an account inside the guest (not Proxmox's cloud-init password).")
        {
            BrokerField.Text("User", Config?.Os == HostOs.Windows ? "Administrator" : "root"),
            BrokerField.Password("Password", ""),
            BrokerField.Password("Repeat", ""),
        };
        form.Validate = f => f.Value("User").Trim().Length == 0 ? "Name the user."
            : f.Value("Password").Length < 5 ? "At least 5 characters."
            : f.Value("Password") != f.Value("Repeat") ? "The two passwords differ." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (user, password) = (form.Value("User").Trim(), form.Value("Password"));
        form["Password"].Value = form["Repeat"].Value = "";
        await AgentAsync("Set a password", async (client, guest, ct) =>
        {
            await client.AgentSetPasswordAsync(guest, user, password, ct);
            return $"The password of {user} is set.";
        });
    }

    [RelayCommand]
    async Task FreezeGuest()
    {
        if (Row is not { } row || !AgentRunning) return;
        if (!await Ui.ConfirmAsync("Freeze file systems", $"Freeze the file systems of {row.Name}? Every write in the guest waits until you thaw them: thaw soon. (Backups and snapshots freeze and thaw by themselves.)", "Freeze", danger: true)) return;
        await AgentAsync("Freeze", async (client, guest, ct) => $"Frozen: {await client.AgentCommandAsync(guest, "fsfreeze-freeze", ct)} file system(s).", refresh: true);
    }

    [RelayCommand]
    Task ThawGuest() => AgentRunning
        ? AgentAsync("Thaw", async (client, guest, ct) => $"Thawed: {await client.AgentCommandAsync(guest, "fsfreeze-thaw", ct)} file system(s).", refresh: true)
        : Task.CompletedTask;

    [RelayCommand]
    Task TrimGuest() => AgentRunning
        ? AgentAsync("Trim", async (client, guest, ct) => $"fstrim: {await client.AgentCommandAsync(guest, "fstrim", ct)}")
        : Task.CompletedTask;
}
