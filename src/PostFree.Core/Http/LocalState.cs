using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PostFree.Core.Storage;

namespace PostFree.Core.Http;

/// <summary>Per-workspace local-only state in .postfree/state.json: active environment and per-environment "current values".
/// Secret values are DPAPI-encrypted (CurrentUser) on Windows.</summary>
public sealed class LocalState
{
    const string DpapiPrefix = "dpapi:";

    sealed class StateFile
    {
        public Guid? ActiveEnvironmentId { get; set; }
        public Dictionary<Guid, Dictionary<string, string>> Values { get; set; } = [];
        public Dictionary<Guid, Dictionary<string, string>> Secrets { get; set; } = [];
    }

    readonly string _path;
    // In memory everything is plaintext; Secrets are only encrypted on disk.
    readonly Dictionary<Guid, Dictionary<string, string>> _values, _secrets;

    LocalState(string path, StateFile file)
    {
        _path = path;
        ActiveEnvironmentId = file.ActiveEnvironmentId;
        _values = file.Values;
        _secrets = file.Secrets.ToDictionary(e => e.Key, e => e.Value
            .Select(kv => (kv.Key, Value: Unprotect(kv.Value)))
            .Where(kv => kv.Value is not null)
            .ToDictionary(kv => kv.Key, kv => kv.Value!));
    }

    public Guid? ActiveEnvironmentId { get; set; }

    public static LocalState Load(string workspaceRoot)
    {
        var path = Path.Combine(workspaceRoot, WorkspaceStore.LocalDir, "state.json");
        var file = File.Exists(path) ? JsonSerializer.Deserialize<StateFile>(File.ReadAllText(path), WorkspaceStore.Json) : null;
        return new LocalState(path, file ?? new StateFile());
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var file = new StateFile
        {
            ActiveEnvironmentId = ActiveEnvironmentId,
            Values = _values,
            Secrets = _secrets.ToDictionary(e => e.Key, e => e.Value.ToDictionary(kv => kv.Key, kv => Protect(kv.Value))),
        };
        WorkspaceStore.WriteAtomic(_path, JsonSerializer.SerializeToUtf8Bytes(file, WorkspaceStore.Json)); // a torn write would lose the secrets
    }

    /// <summary>Current values (secrets included, decrypted) for <c>VariableContext.For(..., envValues)</c>.</summary>
    public IReadOnlyDictionary<string, string> CurrentValues(Guid envId)
    {
        var result = new Dictionary<string, string>(_values.GetValueOrDefault(envId) ?? []);
        foreach (var (k, v) in _secrets.GetValueOrDefault(envId) ?? []) result[k] = v;
        return result;
    }

    public void Set(Guid envId, string key, string value, bool secret = false)
    {
        Remove(envId, key);
        var target = secret ? _secrets : _values;
        (target.TryGetValue(envId, out var d) ? d : target[envId] = [])[key] = value;
    }

    public void Remove(Guid envId, string key)
    {
        _values.GetValueOrDefault(envId)?.Remove(key);
        _secrets.GetValueOrDefault(envId)?.Remove(key);
    }

    static string Protect(string value) => OperatingSystem.IsWindows()
        ? DpapiPrefix + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser))
        : value; // NOTE: no OS keychain off Windows, secrets stored plain in the gitignored .postfree/; use libsecret/Keychain if PostFree ships there.

    /// <summary>Null if the value can't be decrypted (another user/machine): it's dropped rather than crashing the load.</summary>
    static string? Unprotect(string value)
    {
        if (!value.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return value;
        if (!OperatingSystem.IsWindows()) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value[DpapiPrefix.Length..]), null, DataProtectionScope.CurrentUser)); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }
}
