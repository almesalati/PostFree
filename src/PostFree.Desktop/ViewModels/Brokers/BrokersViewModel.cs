using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Brokers;
using PostFree.Core.Http;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The workspace's message brokers (<see cref="WorkspaceViewModel.Brokers"/>): the brokers/ files, the Message brokers pane, passwords
/// (local state only) and the broker tabs. File writes run on the pool one at a time; the list is then read again and swapped in on
/// the UI thread, which is also how git pulls and teammates' changes land (as the databases do).
/// </summary>
public sealed partial class BrokersViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    const string PasswordKey = "password";
    readonly SemaphoreSlim _gate = new(1, 1);
    Task _tail = Task.CompletedTask;

    public BrokersViewModel(WorkspaceViewModel owner)
    {
        Owner = owner;
        WeakReferenceMessenger.Default.Register(this);
    }

    public WorkspaceViewModel Owner { get; }
    public BrokerList List { get; private set; } = new();
    public bool IsLoaded { get; private set; }

    /// <summary>The brokers in order (the pane shows them, filtered).</summary>
    [ObservableProperty] public partial IReadOnlyList<BrokerModel> Brokers { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<BrokerModel> Shown { get; private set; } = [];
    [ObservableProperty] public partial BrokerModel? Selected { get; set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;

    /// <summary>The list was replaced (UI thread): tabs re-find their broker by id.</summary>
    public event Action? ListChanged;

    /// <summary>Completes when queued file work has finished.</summary>
    public Task WhenIdle => _tail;

    Task Track(Task task)
    {
        _tail = _tail.IsCompleted ? task : Task.WhenAll(_tail, task);
        return task;
    }

    partial void OnFilterChanged(string value) => ApplyFilter();

    void ApplyFilter()
    {
        var f = Filter.Trim();
        Shown = f.Length == 0 ? Brokers : [.. Brokers.Where(b => b.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || b.ApiUrl.Contains(f, StringComparison.OrdinalIgnoreCase))];
    }

    // ---- Load and write ----

    public Task ReloadAsync() => Track(Locked(() => Task.CompletedTask));

    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace == Owner && m.Kind == ChangeKind.Reloaded) _ = ReloadAsync();
    }

    async Task Locked(Func<Task> write, string? commit = null)
    {
        await _gate.WaitAsync();
        try
        {
            var t0 = Perf.Now;
            BrokerList list;
            try
            {
                await write();
                list = await Task.Run(Owner.Store.LoadBrokers);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _ = Ui.AlertAsync("PostFree", ex.Message);
                return;
            }
            List = list;
            IsLoaded = true;
            var selected = Selected?.Id;
            Brokers = list.Brokers;
            IsEmpty = Brokers.Count == 0;
            ApplyFilter();
            Selected = Brokers.FirstOrDefault(b => b.Id == selected);
            if (list.Notices.Count > 0) Owner.Notice = $"Message brokers: {string.Join(" ", list.Notices)}";
            ListChanged?.Invoke();
            Perf.Log($"brokers load + apply ({list.Brokers.Count})", t0);
            if (commit is not null) Owner.Changed(commit);
        }
        finally { _gate.Release(); }
    }

    /// <summary>A remote change (realtime) to a file under brokers/: put it on disk as given, then re-read.</summary>
    internal bool ApplyRemote(string path, string? content, string? movedTo = null)
    {
        if (!DatabasesViewModel.ApplyRemoteFile(path, content, movedTo)) return false;
        _ = ReloadAsync();
        return true;
    }

    /// <summary>Saves a broker (a copy the dialog edited); the password goes to local state only.</summary>
    public Task SaveAsync(BrokerModel broker, string? password, bool passwordChanged)
    {
        if (passwordChanged) SetPassword(broker.Id, password);
        if (broker.Path.Length == 0) broker.Seq = Brokers.Select(b => b.Seq).DefaultIfEmpty(-1).Max() + 1;
        return Track(Locked(() => Task.Run(() => Owner.Store.Save(broker)), $"Save message broker {broker.Name}"));
    }

    public static BrokerModel Clone(BrokerModel b)
    {
        var copy = JsonSerializer.Deserialize<BrokerModel>(JsonSerializer.Serialize(b, WorkspaceStore.Json), WorkspaceStore.Json)!;
        copy.Path = b.Path;
        return copy;
    }

    // ---- Passwords and targets ----

    public string? Password(BrokerModel b) => Owner.State.CurrentValues(b.Id).GetValueOrDefault(PasswordKey);

    public void SetPassword(Guid id, string? password)
    {
        if (string.IsNullOrEmpty(password)) Owner.State.Remove(id, PasswordKey);
        else Owner.State.Set(id, PasswordKey, password, secret: true);
        Owner.SaveState();
    }

    /// <summary>The broker as it is reached now: the active environment's variables, the password (UI thread).</summary>
    /// <exception cref="ArgumentException">A URL that isn't one.</exception>
    public BrokerTarget Target(BrokerModel b) => BrokerTarget.From(b, Password(b), Owner.Databases.Variables().Resolve, Owner.Workspace.Root);

    // ---- Commands (pane, menus) ----

    [RelayCommand]
    public async Task New()
    {
        if (await EditAsync(null) is { } saved) Open(saved);
    }

    [RelayCommand] Task Edit(BrokerModel? broker) => broker is null ? Task.CompletedTask : EditAsync(broker);

    [RelayCommand]
    public void Open(BrokerModel? broker)
    {
        if (broker is not null) Owner.OpenBroker(broker);
    }

    [RelayCommand]
    async Task Delete(BrokerModel? broker)
    {
        if (broker is null || !await Ui.ConfirmAsync("Delete message broker", $"Delete \"{broker.Name}\" from the workspace? The broker itself is not touched.", "Delete", danger: true)) return;
        SetPassword(broker.Id, null);
        var path = broker.Path;
        await Track(Locked(() => Task.Run(() => Owner.Store.DeleteBroker(path)), $"Delete message broker {broker.Name}"));
    }

    [RelayCommand] Task CopyApiUrl(BrokerModel? broker) => broker is null ? Task.CompletedTask : Ui.CopyTextAsync(broker.ApiUrl);

    [RelayCommand] Task Refresh() => ReloadAsync();

    /// <summary>New / Edit broker: a form, with Test connection; returns the saved copy, or null when cancelled.</summary>
    public async Task<BrokerModel?> EditAsync(BrokerModel? existing)
    {
        var b = existing is null ? new BrokerModel { Name = "rabbitmq", Username = "guest" } : Clone(existing);
        var hadPassword = existing is not null && Password(existing) is { Length: > 0 };
        var form = new BrokerFormViewModel(existing is null ? "New message broker" : $"Edit {existing.Name}", "Save",
            "RabbitMQ through its management plugin (HTTP API) and, for the live tail, publisher confirms and the firehose, AMQP. "
            + "The settings are a workspace file shared through git; the password stays on this computer.")
        {
            BrokerField.Text("Name", b.Name, "orders-bus"),
            BrokerField.Text("Management API URL", b.ApiUrl, "http://localhost:15672 or {{rabbitApi}}", mono: true),
            BrokerField.Text("AMQP URL", b.AmqpUrl ?? "", "amqp://localhost:5672 (empty: the API host on 5672, or 5671 for https)", mono: true),
            BrokerField.Text("User", b.Username ?? "", "guest"),
            BrokerField.Password("Password", hadPassword ? Placeholder : "", "Kept on this computer only (protected by the OS keyring), never in the workspace files"),
            BrokerField.Text("Virtual host", b.Vhost ?? "", "Lists start on this virtual host (empty: all)"),
            BrokerField.Text("CA certificate", b.CaCertificate ?? "", "PEM file to trust (absolute, or relative to the workspace)", mono: true),
            BrokerField.Check("Accept any TLS certificate", b.TlsSkipVerify, "For a lab broker with a self-signed certificate only"),
        };
        form.Validate = f => f.Value("Name").Trim().Length == 0 ? "Give the broker a name." : null;
        form.Test = async f =>
        {
            var model = Apply(Clone(b), f);
            var password = f.Value("Password") is var p && p == Placeholder ? existing is null ? null : Password(existing) : p;
            using var api = new RabbitApi(BrokerTarget.From(model, password, Owner.Databases.Variables().Resolve, Owner.Workspace.Root));
            var who = await api.WhoAmIAsync(CancellationToken.None);
            using var overview = await api.OverviewAsync(CancellationToken.None);
            var r = overview.RootElement;
            return $"Connected as {who} to RabbitMQ {RabbitTables.Get(r, "rabbitmq_version")} (Erlang {RabbitTables.Get(r, "erlang_version")}), cluster {RabbitTables.Get(r, "cluster_name")}.";
        };
        if (await Ui.ShowDialogAsync(form) != true) return null;
        Apply(b, form);
        var typed = form.Value("Password");
        await SaveAsync(b, typed, typed != Placeholder);
        return List.Find(b.Id);
    }

    /// <summary>Shown in the password box of a broker that has one: left as is, the password doesn't change.</summary>
    const string Placeholder = "••••••••";

    static BrokerModel Apply(BrokerModel b, BrokerFormViewModel f)
    {
        static string? N(string s) => s.Trim() is { Length: > 0 } t ? t : null;
        b.Name = f.Value("Name").Trim();
        b.ApiUrl = f.Value("Management API URL").Trim();
        b.AmqpUrl = N(f.Value("AMQP URL"));
        b.Username = N(f.Value("User"));
        b.Vhost = N(f.Value("Virtual host"));
        b.CaCertificate = N(f.Value("CA certificate"));
        b.TlsSkipVerify = f.Checked("Accept any TLS certificate");
        return b;
    }

    internal void Close() => WeakReferenceMessenger.Default.UnregisterAll(this);
}
