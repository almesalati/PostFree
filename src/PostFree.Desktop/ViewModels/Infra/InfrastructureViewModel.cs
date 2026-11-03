using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Http;
using PostFree.Core.Infra;
using PostFree.Core.Model;
using YamlDotNet.Core;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The workspace's infrastructure inventory (<see cref="WorkspaceViewModel.Infra"/>): the live items the tabs show, the validation
/// issues, the <c>{{infra.*}}</c> variables and the latest health checks. Every read and write of the files runs on the pool, one at a
/// time (<see cref="_gate"/>); live items change only on the UI thread while the gate is held, so pool work under the gate can read
/// them. Items keep their identity by id across reloads (updated in place), so open editors stay bound.
/// </summary>
public sealed partial class InfrastructureViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Dictionary<Guid, HealthResult> _health = [];
    /// <summary>File text of each live item as last read or written: a reload touches only the items whose file changed.</summary>
    readonly Dictionary<Guid, string> _texts = [];
    CancellationTokenSource? _check;
    Task _tail = Task.CompletedTask;
    bool _reloadQueued;

    public InfrastructureViewModel(WorkspaceViewModel owner)
    {
        Owner = owner;
        Store = new InfraStore(owner.Workspace.Root);
        WeakReferenceMessenger.Default.Register(this);
    }

    public WorkspaceViewModel Owner { get; }
    public InfraStore Store { get; }

    /// <summary>The live items (UI thread).</summary>
    public InfraInventory Inventory { get; } = new();
    /// <summary>Files the last load skipped.</summary>
    public IReadOnlyList<string> Notices { get; private set; } = [];
    public IReadOnlyList<InfraIssue> Issues { get; private set; } = [];
    public IReadOnlyDictionary<Guid, HealthResult> Health => _health;
    public bool IsLoaded { get; private set; }

    /// <summary>"3 up · 1 down" after a check.</summary>
    [ObservableProperty] public partial string HealthSummary { get; private set; } = "";
    [ObservableProperty] public partial bool IsChecking { get; private set; }

    /// <summary>Items, issues or health changed (UI thread): the tabs refresh.</summary>
    public event Action? Changed;

    /// <summary>Completes when the work queued so far (loads, writes, checks) has finished.</summary>
    public Task WhenIdle => _tail;

    T Track<T>(T task) where T : Task
    {
        _tail = _tail.IsCompleted ? task : Task.WhenAll(_tail, task);
        return task;
    }

    /// <summary>
    /// Runs <paramref name="body"/> under the gate; file errors become an alert (the live items are then unchanged). With
    /// <paramref name="derive"/>, issues and variables are recomputed after it (on the pool) and <see cref="Changed"/> raised.
    /// </summary>
    async Task Locked(Func<Task> body, bool derive = true)
    {
        await _gate.WaitAsync();
        try
        {
            try { await body(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or YamlException or InvalidDataException)
            {
                _ = Ui.AlertAsync("PostFree", ex.Message);
            }
            if (derive) await DeriveAsync();
        }
        finally { _gate.Release(); }
    }

    async Task DeriveAsync()
    {
        var (issues, vars) = await Task.Run(() => (InfraValidator.Validate(Inventory), InfraVariables.Build(Inventory)));
        Issues = issues;
        Owner.Workspace.Infra = vars;
        Changed?.Invoke();
    }

    // ---- Load ----

    /// <summary>Reads every file on the pool and updates the live items in place.</summary>
    public Task LoadAsync()
    {
        _reloadQueued = true;
        return Track(Locked(async () =>
        {
            _reloadQueued = false;
            var (loaded, texts) = await Task.Run(() =>
            {
                var r = Store.Load();
                return (r, r.Inventory.Items.ToDictionary(i => i.Id, InfraStore.Serialize));
            });
            var t = Perf.Now;
            Apply(loaded.Inventory, texts);
            Notices = loaded.Notices;
            if (loaded.Notices.Count > 0) Owner.Notice = $"Infrastructure: {string.Join(" ", loaded.Notices)}";
            IsLoaded = true;
            Perf.Log($"infra load apply ({loaded.Inventory.Items.Count})", t);
        }));
    }

    /// <summary>A git pull or branch switch rewrote the files.</summary>
    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace == Owner && m.Kind == ChangeKind.Reloaded && !_reloadQueued) _ = LoadAsync();
    }

    /// <summary>UI thread, under the gate: same id and type → updated in place (editors are told), new ids added, missing ones removed.</summary>
    void Apply(InfraInventory fresh, Dictionary<Guid, string> texts)
    {
        var live = Inventory.Items.ToDictionary(i => i.Id);
        List<(InfraItem Item, ChangeKind Kind)> events = [];
        List<InfraItem> next = new(fresh.Items.Count);
        foreach (var item in fresh.Items)
        {
            if (live.Remove(item.Id, out var old) && old.GetType() == item.GetType())
            {
                old.Path = item.Path;
                if (_texts.GetValueOrDefault(item.Id) != texts[item.Id])
                {
                    CopyInto(old, item);
                    events.Add((old, ChangeKind.Updated));
                }
                next.Add(old);
                continue;
            }
            if (old is not null) events.Add((old, ChangeKind.Deleted)); // moved to another category: a new item
            next.Add(item);
        }
        foreach (var gone in live.Values)
        {
            events.Add((gone, ChangeKind.Deleted));
            _health.Remove(gone.Id);
        }
        Inventory.Items.Clear();
        Inventory.Items.AddRange(next);
        _texts.Clear();
        foreach (var (id, text) in texts) _texts[id] = text;
        foreach (var (item, kind) in events) Owner.PublishInfra(item, kind, remote: true);
    }

    static readonly ConcurrentDictionary<Type, PropertyInfo[]> Props = new();

    /// <summary>Copies every saved field (not the path). Lists are shared with <paramref name="source"/>, which nothing edits afterwards.</summary>
    internal static void CopyInto(InfraItem target, InfraItem source)
    {
        var props = Props.GetOrAdd(target.GetType(), t => [.. t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p is { CanRead: true, CanWrite: true, Name: not nameof(InfraItem.Path) } && p.GetIndexParameters().Length == 0)]);
        foreach (var p in props) p.SetValue(target, p.GetValue(source));
    }

    // ---- Writes ----

    /// <summary>
    /// The editor's save: <paramref name="snapshot"/> (a copy of its edits) goes into the live item, then to disk on the pool; a rename
    /// moves the file. A live item no longer in the inventory (deleted remotely, saved as new) is added back.
    /// </summary>
    internal Task SaveAsync(InfraItem live, InfraItem snapshot) => Track(Locked(async () =>
    {
        if (!Inventory.Items.Contains(live)) Inventory.Items.Add(live);
        CopyInto(live, snapshot);
        var text = await Task.Run(() =>
        {
            Store.Save(snapshot);
            return InfraStore.Serialize(snapshot);
        });
        live.Path = snapshot.Path;
        _texts[live.Id] = text;
    }));

    /// <summary>A new item named "New server" (system, service, network), written, then opened in the editor. Null if the write failed.</summary>
    /// <param name="setup">Fills in the new item before it is written (the rack builder sets its rack and unit).</param>
    public async Task<InfraItem?> NewAsync(InfraCategory category, Action<InfraItem>? setup = null)
    {
        InfraItem item = category switch
        {
            InfraCategory.Hardware => new HardwareItem { Name = "New server" },
            InfraCategory.System => new SystemItem { Name = "New system" },
            InfraCategory.Service => new ServiceItem { Name = "New service" },
            _ => new NetworkItem { Name = "New network" },
        };
        setup?.Invoke(item);
        var added = false;
        await Track(Locked(async () =>
        {
            var text = await Task.Run(() =>
            {
                Store.Save(item);
                return InfraStore.Serialize(item);
            });
            Inventory.Items.Add(item);
            _texts[item.Id] = text;
            added = true;
            Owner.Changed($"Add infra {item.Name}");
        }));
        if (!added) return null;
        Owner.OpenInfraItem(item);
        return item;
    }

    /// <summary>
    /// Rack builder: puts <paramref name="item"/> in <paramref name="rack"/> at <paramref name="unit"/> (its bottom unit) in
    /// <paramref name="location"/>, or takes it out of its rack when <paramref name="rack"/> is null (the location stays); saved at once.
    /// </summary>
    public Task PlaceAsync(HardwareItem item, string? location, string? rack, int? unit) => Track(Locked(async () =>
    {
        var copy = InfraStore.Clone(item);
        (copy.Location, copy.Rack, copy.RackUnit) = (rack is null ? item.Location : location, rack, rack is null ? null : unit);
        var text = await Task.Run(() =>
        {
            Store.Save(copy);
            return InfraStore.Serialize(copy);
        });
        CopyInto(item, copy);
        item.Path = copy.Path;
        _texts[item.Id] = text;
        Owner.PublishInfra(item, ChangeKind.Updated, remote: true); // an open editor shows the new position
        Owner.Changed(rack is null ? $"Remove {item.Name} from its rack" : $"Rack {item.Name} in {rack} U{unit}");
    }));

    public async Task<bool> DeleteAsync(InfraItem item)
    {
        if (!await Ui.ConfirmAsync("Delete item", $"Delete \"{item.Name}\" from the inventory? This cannot be undone.", "Delete", danger: true))
            return false;
        await DeleteCoreAsync(item);
        return true;
    }

    /// <summary>Deletes the file; the item's editor closes. References to it from other items become validation issues.</summary>
    internal Task DeleteCoreAsync(InfraItem item) => Track(Locked(async () =>
    {
        var path = item.Path;
        await Task.Run(() => { if (path.Length > 0 && File.Exists(path)) File.Delete(path); });
        Inventory.Items.Remove(item);
        _texts.Remove(item.Id);
        _health.Remove(item.Id);
        Owner.PublishInfra(item, ChangeKind.Deleted, remote: false);
        Owner.Changed($"Delete infra {item.Name}");
    }));

    /// <summary>
    /// Merges scan results into the hardware (matched by MAC, then IP; see <see cref="InfraImport"/>) on copies, saves what was
    /// added or changed, then applies it. Returns how many items were written.
    /// </summary>
    public Task<int> ImportDiscoveredDevicesAsync(IEnumerable<DiscoveredDevice> devices)
    {
        var list = devices.ToList();
        return Track(ImportDevicesCore(list));
    }

    async Task<int> ImportDevicesCore(List<DiscoveredDevice> devices)
    {
        var count = 0;
        await Locked(async () =>
        {
            var (result, texts) = await Task.Run(() =>
            {
                var scratch = new InfraInventory();
                foreach (var item in Inventory.Items) scratch.Items.Add(item is HardwareItem h ? InfraStore.Clone(h) : item);
                var r = InfraImport.ImportDiscoveredDevices(scratch, devices);
                Dictionary<Guid, string> written = [];
                foreach (var item in r.Added.Concat(r.Updated))
                {
                    Store.Save(item);
                    written[item.Id] = InfraStore.Serialize(item);
                }
                return (r, written);
            });
            foreach (var u in result.Updated)
            {
                if (Inventory.Find(u.Id) is not HardwareItem live) continue;
                CopyInto(live, u);
                live.Path = u.Path;
                Owner.PublishInfra(live, ChangeKind.Updated, remote: true);
            }
            foreach (var a in result.Added)
                if (Inventory.Find(a.Id) is null) Inventory.Items.Add(a);
            foreach (var (id, text) in texts) _texts[id] = text;
            count = texts.Count;
            if (count > 0) Owner.Changed($"Import {WorkspaceHomeViewModel.Plural(count, "device")}");
        });
        return count;
    }

    // ---- Import / export ----

    const string YamlFilter = "YAML (*.yaml)|*.yaml;*.yml", CsvFilter = "CSV (*.csv)|*.csv";

    public async Task ExportYamlAsync()
    {
        if (await Ui.PickSaveFileAsync("Export inventory", "infrastructure.yaml", YamlFilter) is { } path) await ExportAsync(path, InfraExport.ToYaml);
    }

    public async Task ExportCsvAsync()
    {
        if (await Ui.PickSaveFileAsync("Export inventory as CSV", "infrastructure.csv", CsvFilter) is { } path) await ExportAsync(path, InfraExport.ToCsv);
    }

    internal Task ExportAsync(string path, Func<InfraInventory, string> format) =>
        Track(Locked(() => Task.Run(() => File.WriteAllText(path, format(Inventory))), derive: false));

    public async Task ImportYamlAsync()
    {
        if (await Ui.PickOpenFileAsync("Import inventory", YamlFilter) is { } path) await ImportYamlFileAsync(path);
    }

    /// <summary>Merges a whole-inventory document by id: existing items are updated (the file follows the name), new ones added.</summary>
    internal Task<int> ImportYamlFileAsync(string path) => Track(ImportYamlCore(path));

    async Task<int> ImportYamlCore(string path)
    {
        var count = 0;
        await Locked(async () =>
        {
            var (items, replaced, texts) = await Task.Run(() =>
            {
                var doc = InfraExport.FromYaml(File.ReadAllText(path));
                HashSet<Guid> seen = [];
                List<InfraItem> saved = [];
                List<InfraItem> replaced = [];
                foreach (var item in doc.Items)
                {
                    if (!seen.Add(item.Id)) continue;
                    if (Inventory.Find(item.Id) is { } existing)
                    {
                        if (existing.GetType() == item.GetType()) item.Path = existing.Path;
                        else
                        {
                            InfraStore.Delete(existing); // another category: a new file
                            replaced.Add(existing);
                        }
                    }
                    Store.Save(item);
                    saved.Add(item);
                }
                return (saved, replaced, saved.ToDictionary(i => i.Id, InfraStore.Serialize));
            });
            foreach (var old in replaced)
            {
                Inventory.Items.Remove(old);
                Owner.PublishInfra(old, ChangeKind.Deleted, remote: true);
            }
            foreach (var item in items)
            {
                if (Inventory.Find(item.Id) is { } live)
                {
                    CopyInto(live, item);
                    live.Path = item.Path;
                    Owner.PublishInfra(live, ChangeKind.Updated, remote: true);
                }
                else Inventory.Items.Add(item);
                _texts[item.Id] = texts[item.Id];
            }
            count = items.Count;
            if (count > 0) Owner.Changed($"Import {WorkspaceHomeViewModel.Plural(count, "infra item")}");
        });
        return count;
    }

    // ---- Services ----

    /// <summary>Globals, the inventory's values, then the active environment with its local current values.</summary>
    VariableContext Variables()
    {
        var vars = new VariableContext();
        foreach (var kv in Owner.Workspace.Info.Globals.Where(k => k.Enabled)) vars.Globals[kv.Key] = kv.Value;
        vars.AddInfra(Owner.Workspace);
        if (Owner.ActiveEnvironment is { } env) vars.AddEnvironment(env, Owner.State.CurrentValues(env.Id));
        return vars;
    }

    /// <summary>Checks every service on the pool (a new check cancels the running one); results land on the UI thread.</summary>
    // NOTE: not under the write gate (a check can take seconds): it reads the services' endpoints while a save may replace them.
    public Task CheckAllServicesAsync() => Track(CheckCore([.. Inventory.Services]));

    /// <summary>One service (the editor's Check now: its unsaved edits).</summary>
    public Task CheckAsync(ServiceItem service) => Track(CheckCore([service]));

    public void CancelCheck() => _check?.Cancel();

    async Task CheckCore(List<ServiceItem> services)
    {
        _check?.Cancel();
        using var cts = _check = new CancellationTokenSource();
        var vars = Variables();
        IsChecking = true;
        HealthSummary = $"Checking {WorkspaceHomeViewModel.Plural(services.Count, "service")}…";
        try
        {
            var results = await Task.Run(() => InfraServices.CheckAllAsync(services, Owner.Engine, vars, cts.Token), cts.Token);
            foreach (var r in results) _health[r.ServiceId] = r;
            Summarize();
            Changed?.Invoke();
        }
        catch (OperationCanceledException) { HealthSummary = "Check cancelled"; }
        finally
        {
            if (_check == cts)
            {
                _check = null;
                IsChecking = false;
            }
        }
    }

    void Summarize()
    {
        var (up, down) = (0, 0);
        foreach (var s in Inventory.Services)
        {
            if (!_health.TryGetValue(s.Id, out var r)) continue;
            if (r.Up) up++;
            else down++;
        }
        HealthSummary = $"{up} up · {down} down";
    }

    /// <summary>
    /// A new HTTP request for the service (its name, <see cref="InfraServices.UrlOf"/>) in the sidebar's collection, else the first one,
    /// else a new "Infrastructure" collection; then opened.
    /// </summary>
    public async Task<RequestItem?> OpenAsRequestAsync(ServiceItem service)
    {
        var (name, url) = (service.Name, InfraServices.UrlOf(service) ?? "");
        var folder = Owner.Sidebar.ActiveFolder ?? Owner.Workspace.Collections.FirstOrDefault()
            ?? await Owner.CreateAsync(null, "Add collection Infrastructure", (ws, _) => Owner.Store.CreateCollection(ws, "Infrastructure"), rename: false);
        if (folder is null) return null;
        var request = await Owner.CreateAsync(folder, $"Add request to {folder.Name}", (_, parent) =>
        {
            var r = Owner.Store.CreateRequest(parent!, name);
            r.Url = url;
            Owner.Store.Save(r);
            return r;
        }, rename: false);
        if (request is not null) Owner.Open(request);
        return request;
    }
}
