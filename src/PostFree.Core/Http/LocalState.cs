using System.Text.Json;
using PostFree.Core.Storage;

namespace PostFree.Core.Http;

/// <summary>Per-workspace local-only state in .postfree/state.json: active environment, per-environment "current values" and
/// remembered <c>{{$prompt}}</c> answers.
/// Secret values are protected with the OS keyring (<see cref="SecretProtector"/>).</summary>
public sealed class LocalState
{
    sealed class StateFile
    {
        public Guid? ActiveEnvironmentId { get; set; }
        public Dictionary<Guid, Dictionary<string, string>> Values { get; set; } = [];
        public Dictionary<Guid, Dictionary<string, string>> Secrets { get; set; } = [];
        public Dictionary<string, string> PromptValues { get; set; } = [];
    }

    /// <summary>Value null: stored here but unreadable on this machine/user (kept as-is). Stored null or Dirty: protect on save.</summary>
    sealed class Secret(string? value, string? stored)
    {
        public string? Value = value;
        public string? Stored = stored;
        public bool Dirty = stored is null || !SecretProtector.IsProtected(stored); // plain text from older builds migrates on save
    }

    readonly string _path;
    readonly Dictionary<Guid, Dictionary<string, string>> _values;
    readonly Dictionary<Guid, Dictionary<string, Secret>> _secrets;
    readonly List<string> _orphans = []; // removed secrets' keyring entries, deleted once state.json no longer points at them

    LocalState(string path, StateFile file)
    {
        _path = path;
        ActiveEnvironmentId = file.ActiveEnvironmentId;
        PromptValues = file.PromptValues;
        _values = file.Values;
        _secrets = file.Secrets.ToDictionary(e => e.Key, e => e.Value.ToDictionary(kv => kv.Key, kv => new Secret(SecretProtector.Unprotect(kv.Value), kv.Value)));
    }

    public Guid? ActiveEnvironmentId { get; set; }

    /// <summary>Last answers of <c>{{$prompt … remember}}</c> by label, offered next time. Never secret prompts.</summary>
    public Dictionary<string, string> PromptValues { get; }

    public static LocalState Load(string workspaceRoot)
    {
        var path = Path.Combine(workspaceRoot, WorkspaceStore.LocalDir, "state.json");
        var file = File.Exists(path) ? JsonSerializer.Deserialize<StateFile>(File.ReadAllText(path), WorkspaceStore.Json) : null;
        return new LocalState(path, file ?? new StateFile());
    }

    /// <exception cref="IOException">Also when a secret can't be protected (no OS keyring): nothing is written then.</exception>
    public void Save()
    {
        foreach (var s in _secrets.Values.SelectMany(d => d.Values).Where(s => s.Dirty && s.Value is not null))
            (s.Stored, s.Dirty) = (SecretProtector.Protect(s.Value!, s.Stored), false);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var file = new StateFile
        {
            ActiveEnvironmentId = ActiveEnvironmentId,
            Values = _values,
            PromptValues = PromptValues,
            Secrets = _secrets.ToDictionary(e => e.Key, e => e.Value.ToDictionary(kv => kv.Key, kv => kv.Value.Stored!)),
        };
        WorkspaceStore.WriteAtomic(_path, JsonSerializer.SerializeToUtf8Bytes(file, WorkspaceStore.Json)); // a torn write would lose the secrets
        foreach (var orphan in _orphans) SecretProtector.Delete(orphan);
        _orphans.Clear();
    }

    /// <summary>Current values (secrets included, decrypted) for <c>VariableContext.For(..., envValues)</c>.</summary>
    public IReadOnlyDictionary<string, string> CurrentValues(Guid envId)
    {
        var result = new Dictionary<string, string>(_values.GetValueOrDefault(envId) ?? []);
        foreach (var (k, s) in _secrets.GetValueOrDefault(envId) ?? [])
            if (s.Value is not null) result[k] = s.Value;
        return result;
    }

    public void Set(Guid envId, string key, string value, bool secret = false)
    {
        var old = _secrets.GetValueOrDefault(envId)?.GetValueOrDefault(key);
        if (secret && old is not null)
        {
            (old.Value, old.Dirty) = (value, true); // same keyring entry
            return;
        }
        Remove(envId, key);
        if (secret) (_secrets.TryGetValue(envId, out var s) ? s : _secrets[envId] = [])[key] = new Secret(value, null);
        else (_values.TryGetValue(envId, out var d) ? d : _values[envId] = [])[key] = value;
    }

    public void Remove(Guid envId, string key)
    {
        _values.GetValueOrDefault(envId)?.Remove(key);
        if (_secrets.GetValueOrDefault(envId) is { } secrets && secrets.Remove(key, out var gone) && gone.Stored is { } stored) _orphans.Add(stored);
    }
}
