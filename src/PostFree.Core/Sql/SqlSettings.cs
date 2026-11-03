using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using PropertyModels.ComponentModel.DataAnnotations;

namespace PostFree.Core.Sql;

public enum SqliteJournalMode { Default, Wal, Delete, Truncate, Persist, Memory, Off }

/// <summary>
/// A connection's advanced settings: the "settings" object of its .conn.json, null while everything is at its default (most files never
/// have one). Edited in the connection dialog's property grid, so every property carries its category, label and description; the
/// SSL key passphrase is not stored here (<see cref="ClientKeyPassphrase"/> is never serialized: it goes to local state).
/// Property order is the on-disk key order: append, never reorder.
/// </summary>
public sealed record DbConnectionSettings
{
    const string Connection = "Connection", Ssl = "SSL", Pooling = "Pooling", Behaviour = "Behaviour", Sqlite = "SQLite";

    [Category(Connection), DisplayName("Connect timeout (s)"), Description("How long opening a connection may take."), Range(1, 600)]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public int ConnectTimeoutSeconds { get; set; } = 15;

    [Category(Connection), DisplayName("Keepalive (s)"), Description("Seconds between TCP keepalives on an idle connection; 0 is off."), Range(0, 3600)]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public int KeepAliveSeconds { get; set; }

    [Category(Connection), DisplayName("Application name"), Description("Shown in the server's pg_stat_activity.")]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public string ApplicationName { get; set; } = "PostFree";

    [Category(Connection), DisplayName("Search path"), Description("Schemas searched for unqualified names, such as \"app, public\". Empty: the server's default.")]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public string SearchPath { get; set; } = "";

    [Category(Ssl), DisplayName("Root certificate"), Description("CA certificate (PEM) the server's certificate must chain to (Verify CA / Verify full).")]
    [PathBrowsable(PathBrowsableType.File, false), PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public string RootCertificate { get; set; } = "";

    [Category(Ssl), DisplayName("Client certificate"), Description("Certificate (PEM) for servers that ask the client to authenticate with one.")]
    [PathBrowsable(PathBrowsableType.File, false), PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public string ClientCertificate { get; set; } = "";

    [Category(Ssl), DisplayName("Client key"), Description("The client certificate's private key (PEM).")]
    [PathBrowsable(PathBrowsableType.File, false), PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public string ClientKey { get; set; } = "";

    [Category(Pooling), DisplayName("Pooling"), Description("Reuse physical connections between tabs and runs.")]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public bool PoolingEnabled { get; set; } = true;

    [Category(Pooling), DisplayName("Minimum pool size"), Range(0, 100)]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public int MinPoolSize { get; set; }

    [Category(Pooling), DisplayName("Maximum pool size"), Range(1, 1000)]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public int MaxPoolSize { get; set; } = 20;

    [Category(Pooling), DisplayName("Connection lifetime (s)"), Description("Pooled connections older than this are closed; 0 keeps them."), Range(0, 86400)]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    public int ConnectionLifetimeSeconds { get; set; }

    [Category(Behaviour), DisplayName("Statement timeout (s)"), Description("A statement running longer is stopped; 0 waits until you cancel."), Range(0, 86400)]
    public int CommandTimeoutSeconds { get; set; }

    [Category(Behaviour), DisplayName("Rows per fetch"), Description("Rows of a result read at a time; Fetch more reads the next ones."), Range(10, 100000)]
    public int RowsPerFetch { get; set; } = 1000;

    [Category(Behaviour), DisplayName("Confirm destructive statements"),
     Description("Ask before running DROP, TRUNCATE, or a DELETE / UPDATE without WHERE from a query tab.")]
    public bool ConfirmDestructive { get; set; } = true;

    [Category(Sqlite), DisplayName("Journal mode"), Description("PRAGMA journal_mode on open; Default leaves the file's own.")]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Sqlite)]
    public SqliteJournalMode JournalMode { get; set; }

    [Category(Sqlite), DisplayName("Foreign keys"), Description("PRAGMA foreign_keys: enforce REFERENCES constraints.")]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Sqlite)]
    public bool ForeignKeys { get; set; } = true;

    [Category(Sqlite), DisplayName("Busy timeout (ms)"), Description("How long to wait for another writer's lock."), Range(0, 600000)]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Sqlite)]
    public int BusyTimeoutMs { get; set; } = 5000;

    [Category(Sqlite), DisplayName("Cache size (KB)"), Description("PRAGMA cache_size; 0 keeps SQLite's default."), Range(0, 4194304)]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Sqlite)]
    public int CacheSizeKb { get; set; }

    [Category(Behaviour), DisplayName("Auto-commit"),
     Description("On: each statement commits by itself (unless you BEGIN). Off: a query tab's run starts a transaction that stays open until you Commit or Roll back; closing the tab rolls it back.")]
    public bool AutoCommit { get; set; } = true;

    /// <summary>The SSL client key's passphrase: edited here, stored in local state (never in the file).</summary>
    [Category(Ssl), DisplayName("Client key passphrase"), Description("Kept on this computer only, like the password."), PasswordPropertyText(true)]
    [PropertyVisibilityCondition(nameof(Engine), DbEngine.Postgres)]
    [JsonIgnore]
    public string ClientKeyPassphrase { get; set; } = "";

    /// <summary>Which engine's settings show (the dialog sets it); not stored.</summary>
    [Browsable(false), ConditionTarget, JsonIgnore]
    public DbEngine Engine { get; set; }

    /// <summary>What goes in the file: null when everything is at its default, so plain connections have no settings block.</summary>
    public DbConnectionSettings? Stored() => this with { Engine = default, ClientKeyPassphrase = "" } is var s && s == new DbConnectionSettings() ? null : s;
}

public enum SqlKeywordCase { Upper, Lower, Keep }

/// <summary>
/// The SQL client's app-wide preferences (Preferences → SQL, a property grid): how cells read, the data editor's page, autocomplete,
/// the formatter. Raises <see cref="PropertyChanged"/> so the Preferences window saves and open grids repaint.
/// </summary>
public sealed class SqlClientOptions : INotifyPropertyChanged
{
    const string Grid = "Results grid", Editor = "Editor", Data = "Data editor";

    // Explicit fields: the docs build's compiler predates the field keyword.
    string _nullText = "NULL";
    string _dateTimeFormat = "";
    int _maxCellPreview = 200;
    int _dataEditorPageSize = 200;
    bool _autocomplete = true;
    bool _autocompleteWhileTyping = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    [Category(Grid), DisplayName("NULL shows as"), Description("Text of a NULL cell (always shown in italics, apart from empty text).")]
    public string NullText { get => _nullText; set => Set(ref _nullText, string.IsNullOrEmpty(value) ? "NULL" : value); }

    [Category(Grid), DisplayName("Date and time format"),
     Description(".NET format for timestamps and dates, such as yyyy-MM-dd HH:mm:ss. Empty: as the database prints them.")]
    public string DateTimeFormat { get => _dateTimeFormat; set => Set(ref _dateTimeFormat, value ?? ""); }

    [Category(Grid), DisplayName("Cell preview length"), Description("Characters of a value shown in a cell (the viewer shows all)."), Range(20, 2000)]
    public int MaxCellPreview { get => _maxCellPreview; set => Set(ref _maxCellPreview, Math.Clamp(value, 20, 2000)); }

    [Category(Data), DisplayName("Rows per page"), Description("The data editor's first page size."), Range(10, 10000)]
    public int DataEditorPageSize { get => _dataEditorPageSize; set => Set(ref _dataEditorPageSize, Math.Clamp(value, 10, 10000)); }

    [Category(Editor), DisplayName("Autocomplete"), Description("Suggest tables, columns, functions and keywords (Ctrl+Space always works).")]
    public bool Autocomplete { get => _autocomplete; set => Set(ref _autocomplete, value); }

    [Category(Editor), DisplayName("Suggest while typing"), Description("Open suggestions on a word's second letter and after a dot.")]
    public bool AutocompleteWhileTyping { get => _autocompleteWhileTyping; set => Set(ref _autocompleteWhileTyping, value); }

    [Category(Editor), DisplayName("Format keywords as"), Description("The case Format SQL gives keywords; Keep leaves them as typed.")]
    public SqlKeywordCase FormatKeywordCase { get => field; set => Set(ref field, value); }

    /// <summary>A grid value in the chosen date format, or null to show it as is.</summary>
    public string? FormatDate(string text)
    {
        if (DateTimeFormat.Length == 0) return null;
        var s = text.Trim();
        if (s.Length > 3 && s[^3] is '+' or '-' && char.IsDigit(s[^1]) && char.IsDigit(s[^2])) s += ":00";
        try
        {
            return DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var t)
                ? t.ToString(DateTimeFormat, System.Globalization.CultureInfo.CurrentCulture) : null;
        }
        catch (FormatException) { return null; } // a bad format string: as is
    }
}
