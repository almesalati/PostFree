using System.Collections.Concurrent;
using System.Text.Json;
using PostFree.Core.Storage;

namespace PostFree.Core.Http;

/// <summary>Per-workspace local-only state in .postfree/state.json: active environment, per-environment "current values",
/// remembered <c>{{$prompt}}</c> answers and fetched OAuth2 tokens.
/// Secret values and tokens are protected with the OS keyring (<see cref="SecretProtector"/>). Thread-safe: <see cref="SaveAsync"/>
/// writes on the pool while the values are read and changed elsewhere.</summary>
public sealed class LocalState
{
    sealed class StateFile
    {
        public Guid? ActiveEnvironmentId { get; set; }
        public Dictionary<Guid, Dictionary<string, string>> Values { get; set; } = [];
        public Dictionary<Guid, Dictionary<string, string>> Secrets { get; set; } = [];
        public Dictionary<string, string> PromptValues { get; set; } = [];
        public Dictionary<Guid, TokenEntry> Tokens { get; set; } = [];
        /// <summary>Per environment, the current values a script wrote (and nobody changed since).</summary>
        public Dictionary<Guid, HashSet<string>> ScriptSet { get; set; } = [];
    }

    sealed class TokenEntry
    {
        public string Token { get; set; } = "";
        public DateTimeOffset FetchedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
    }

    /// <summary>Value null: stored here but unreadable on this machine/user (kept as-is). Stored null or Dirty: protect on save.</summary>
    sealed class Secret(string? value, string? stored)
    {
        public string? Value = value;
        public string? Stored = stored;
        /// <summary>No longer in the state; a save protecting it right now hands its new keyring entry to the orphans.</summary>
        public bool Removed;
        public bool Dirty = stored is null || !SecretProtector.IsProtected(stored); // plain text from older builds migrates on save
    }

    readonly string _path;
    readonly Dictionary<Guid, Dictionary<string, string>> _values;
    readonly Dictionary<Guid, Dictionary<string, Secret>> _secrets;
    readonly Dictionary<Guid, (Secret Token, DateTimeOffset FetchedAt, DateTimeOffset? ExpiresAt)> _tokens;
    readonly Lock _gate = new();   // the values; never held over the disk or the keyring, so the UI thread doesn't wait on either
    readonly Lock _writer = new(); // one save at a time; taken before _gate
    Task? _queued;                 // a save that hasn't started reading the values yet
    bool _unsaved;
    readonly Dictionary<Guid, HashSet<string>> _scriptSet;
    readonly List<string> _orphans = []; // removed secrets' keyring entries, deleted once state.json no longer points at them

    LocalState(string path, StateFile file)
    {
        _path = path;
        _activeEnvironmentId = file.ActiveEnvironmentId;
        PromptValues = new(file.PromptValues);
        _values = file.Values;
        _scriptSet = file.ScriptSet;
        _secrets = file.Secrets.ToDictionary(e => e.Key, e => e.Value.ToDictionary(kv => kv.Key, kv => new Secret(SecretProtector.Unprotect(kv.Value), kv.Value)));
        _tokens = file.Tokens.ToDictionary(e => e.Key, e => (new Secret(SecretProtector.Unprotect(e.Value.Token), e.Value.Token), e.Value.FetchedAt, e.Value.ExpiresAt));
    }

    Guid? _activeEnvironmentId;
    public Guid? ActiveEnvironmentId
    {
        get { lock (_gate) return _activeEnvironmentId; }
        set { lock (_gate) _activeEnvironmentId = value; }
    }

    /// <summary>Current-value scope of <c>pf.environment</c> while no environment is active. Collections use their own Id.</summary>
    public static readonly Guid NoEnvironmentScope = Guid.Empty;

    /// <summary>Current-value scope of <c>pf.globals</c> (script-set globals, local like an environment's current values).</summary>
    public static readonly Guid GlobalsScope = new("00000000-0000-0000-0000-000000000001");

    /// <summary>Each collection's environment choices, by collection Id (the last one used there, and its default): kept apart from
    /// the collection's own scope, whose values are collection variables.</summary>
    public static readonly Guid EnvironmentChoiceScope = new("00000000-0000-0000-0000-000000000002");

    /// <summary>The connection and database last picked for each saved query and SQL script, while its file doesn't have them yet.</summary>
    public static readonly Guid SqlTargetScope = new("00000000-0000-0000-0000-000000000003");

    /// <summary>Last answers of <c>{{$prompt … remember}}</c> by label, offered next time. Never secret prompts.</summary>
    public ConcurrentDictionary<string, string> PromptValues { get; }

    public static LocalState Load(string workspaceRoot)
    {
        var path = Path.Combine(workspaceRoot, WorkspaceStore.LocalDir, "state.json");
        var file = File.Exists(path) ? JsonSerializer.Deserialize<StateFile>(File.ReadAllText(path), WorkspaceStore.Json) : null;
        return new LocalState(path, file ?? new StateFile());
    }

    /// <summary>Saves on the pool, so no caller waits on the disk or the keyring. Saves asked for before the write starts share it.</summary>
    /// <exception cref="IOException">As <see cref="Save"/>.</exception>
    public Task SaveAsync()
    {
        lock (_gate)
        {
            _unsaved = true;
            return _queued ??= Task.Run(Save);
        }
    }

    /// <summary>Waits for a running save and writes what isn't on disk yet, a failed save included (the workspace closes); nothing otherwise.</summary>
    /// <exception cref="IOException">As <see cref="Save"/>.</exception>
    public void Flush()
    {
        lock (_writer)
        {
            lock (_gate) if (!_unsaved) return;
            Save();
        }
    }

    /// <exception cref="IOException">Also when a secret can't be protected (no OS keyring): nothing is written then.</exception>
    public void Save()
    {
        lock (_writer)
        {
            lock (_gate) _queued = null; // a change from here on may miss this write: it queues the next one
            byte[] json;
            string[] orphans;
            while (true)
            {
                List<(Secret Secret, string Value, string? Stored)> dirty;
                lock (_gate)
                {
                    dirty = [.. _secrets.Values.SelectMany(d => d.Values).Concat(_tokens.Values.Select(t => t.Token))
                        .Where(s => s.Dirty && s.Value is not null).Select(s => (s, s.Value!, s.Stored))];
                    if (dirty.Count == 0)
                    {
                        json = Serialize();
                        orphans = [.. _orphans];
                        _unsaved = false;
                        break;
                    }
                }
                foreach (var (secret, value, stored) in dirty)
                {
                    var token = SecretProtector.Protect(value, stored); // may start a process: outside _gate
                    lock (_gate)
                    {
                        secret.Stored = token;
                        if (secret.Value == value) secret.Dirty = false; // changed meanwhile: the next round protects the new value
                        if (secret.Removed) _orphans.Add(token);
                    }
                }
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                WorkspaceStore.WriteAtomic(_path, json); // a torn write would lose the secrets
            }
            catch
            {
                lock (_gate) _unsaved = true;
                throw;
            }
            foreach (var orphan in orphans) SecretProtector.Delete(orphan);
            lock (_gate) _orphans.RemoveRange(0, orphans.Length); // only ever appended to elsewhere
        }
    }

    byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(new StateFile
    {
        ActiveEnvironmentId = _activeEnvironmentId,
        Values = _values,
        PromptValues = new(PromptValues),
        Secrets = _secrets.ToDictionary(e => e.Key, e => e.Value.ToDictionary(kv => kv.Key, kv => kv.Value.Stored!)),
        ScriptSet = _scriptSet.Where(e => e.Value.Count > 0).ToDictionary(),
        Tokens = _tokens.ToDictionary(e => e.Key, e => new TokenEntry { Token = e.Value.Token.Stored!, FetchedAt = e.Value.FetchedAt, ExpiresAt = e.Value.ExpiresAt }),
    }, WorkspaceStore.Json);

    /// <summary>Current values (secrets included, decrypted) for <c>VariableContext.For(..., envValues)</c>; the ones a script wrote
    /// are listed in <see cref="EnvironmentValues.ScriptSet"/>, so a context built from them still knows (file paths check them).</summary>
    public IReadOnlyDictionary<string, string> CurrentValues(Guid envId)
    {
        lock (_gate)
        {
            var result = new EnvironmentValues(_values.GetValueOrDefault(envId) ?? []);
            foreach (var (k, s) in _secrets.GetValueOrDefault(envId) ?? [])
                if (s.Value is not null) result[k] = s.Value;
            if (_scriptSet.GetValueOrDefault(envId) is { } set) result.ScriptSet.UnionWith(set);
            return result;
        }
    }

    /// <param name="fromScript">The value comes from a script (a run's environment changes). Otherwise a script mark stays only
    /// while the value is unchanged (saving the editor rewrites every value).</param>
    public void Set(Guid envId, string key, string value, bool secret = false, bool fromScript = false)
    {
        lock (_gate)
        {
            var marked = fromScript || IsScriptSet(envId, key) && CurrentValue(envId, key) == value;
            SetValue(envId, key, value, secret);
            if (marked) (_scriptSet.TryGetValue(envId, out var set) ? set : _scriptSet[envId] = []).Add(key);
        }
    }

    public bool IsScriptSet(Guid envId, string key)
    {
        lock (_gate) return _scriptSet.GetValueOrDefault(envId)?.Contains(key) == true;
    }

    /// <summary>One current value (a secret's decrypted), without building the whole set as <see cref="CurrentValues"/> does.</summary>
    public string? CurrentValue(Guid envId, string key)
    {
        lock (_gate)
            return _secrets.GetValueOrDefault(envId)?.GetValueOrDefault(key) is { } secret ? secret.Value : _values.GetValueOrDefault(envId)?.GetValueOrDefault(key);
    }

    // Under _gate.
    void SetValue(Guid envId, string key, string value, bool secret)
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
        lock (_gate)
        {
            _scriptSet.GetValueOrDefault(envId)?.Remove(key);
            _values.GetValueOrDefault(envId)?.Remove(key);
            if (_secrets.GetValueOrDefault(envId) is { } secrets && secrets.Remove(key, out var gone)) Orphan(gone);
        }
    }

    // Under _gate.
    void Orphan(Secret gone)
    {
        gone.Removed = true;
        if (gone.Stored is { } stored) _orphans.Add(stored);
    }

    /// <summary>The OAuth2 token fetched for the item <paramref name="ownerId"/> (request, folder or collection), or null.
    /// Thread-safe: senders read it through <see cref="VariableContext.StoredTokens"/>.</summary>
    public OAuth2Token? GetToken(Guid ownerId)
    {
        lock (_gate)
            return _tokens.TryGetValue(ownerId, out var t) && t.Token.Value is { } token ? new OAuth2Token(token, t.FetchedAt, t.ExpiresAt) : null;
    }

    public void SetToken(Guid ownerId, OAuth2Token token)
    {
        lock (_gate)
        {
            var old = _tokens.GetValueOrDefault(ownerId).Token;
            if (old is not null) (old.Value, old.Dirty) = (token.Token, true); // same keyring entry
            _tokens[ownerId] = (old ?? new Secret(token.Token, null), token.FetchedAt, token.ExpiresAt);
        }
    }

    public void RemoveToken(Guid ownerId)
    {
        lock (_gate)
            if (_tokens.Remove(ownerId, out var gone)) Orphan(gone.Token);
    }
}

/// <summary>An environment's current values, with the names whose value a script wrote.</summary>
public sealed class EnvironmentValues(IDictionary<string, string> values) : Dictionary<string, string>(values)
{
    public HashSet<string> ScriptSet { get; } = new(StringComparer.Ordinal);
}
