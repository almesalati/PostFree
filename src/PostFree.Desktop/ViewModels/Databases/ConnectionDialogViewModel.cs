using System.Data.Common;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

/// <summary>A group choice in the connection dialog: null is the top level.</summary>
public sealed record DbGroupChoice(DbGroup? Group, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// New / Edit connection (modal): engine, host, port, database, user, password (stored locally, never in the workspace file), SSL
/// mode and extra options for PostgreSQL; a file (browse, or create a new database) for SQLite; read-only; the group. Every text
/// field may hold <c>{{variables}}</c>. Test connection opens and closes a connection off the UI thread.
/// </summary>
public sealed partial class ConnectionDialogViewModel : ObservableObject
{
    readonly DatabasesViewModel _owner;
    readonly DbConnectionModel? _existing;
    readonly string? _originalPassword, _originalPassphrase;

    public ConnectionDialogViewModel(DatabasesViewModel owner, DbConnectionModel? existing, DbGroup? group)
    {
        _owner = owner;
        _existing = existing;
        Title = existing is null ? "New connection" : $"Edit {existing.Name}";
        GroupChoices = [new(null, "(top level)"), .. owner.Tree.AllGroups().Select(g => new DbGroupChoice(g, PathOf(g)))];
        SelectedGroup = GroupChoices.FirstOrDefault(c => c.Group?.Id == group?.Id) ?? GroupChoices[0];
        Settings = new DbConnectionSettings { Engine = Engine };
        if (existing is null) return;
        Name = existing.Name;
        Engine = existing.Engine;
        Host = existing.Host ?? "";
        Port = existing.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
        Database = existing.Database ?? "";
        Username = existing.Username ?? "";
        SslMode = existing.SslMode ?? DbSslMode.Prefer;
        File = existing.File ?? "";
        Options = existing.Options ?? "";
        ReadOnly = existing.ReadOnly;
        Password = _originalPassword = owner.Password(existing) ?? "";
        _originalPassphrase = owner.Passphrase(existing) ?? "";
        Settings = (existing.Settings ?? new()) with { Engine = Engine, ClientKeyPassphrase = _originalPassphrase };
    }

    /// <summary>The Advanced property grid's object: a copy, rebuilt for the engine's settings when the engine changes.</summary>
    [ObservableProperty] public partial DbConnectionSettings Settings { get; private set; }

    /// <summary>The SSL key passphrase typed in the grid, and whether it changed (it goes to local state).</summary>
    public (string? Passphrase, bool Changed) PassphraseResult() => (Settings.ClientKeyPassphrase, Settings.ClientKeyPassphrase != (_originalPassphrase ?? ""));

    static string PathOf(DbGroup g) => g.Parent is { Name.Length: > 0 } p ? PathOf(p) + " / " + g.Name : g.Name;

    public string Title { get; }
    public IReadOnlyList<DbEngine> Engines { get; } = Enum.GetValues<DbEngine>();
    public IReadOnlyList<DbSslMode> SslModes { get; } = Enum.GetValues<DbSslMode>();
    public IReadOnlyList<DbGroupChoice> GroupChoices { get; }
    public DbGroup? Group => SelectedGroup?.Group;

    [ObservableProperty] public partial DbGroupChoice? SelectedGroup { get; set; }
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPostgres), nameof(IsSqlite))]
    public partial DbEngine Engine { get; set; } = DbEngine.Postgres;
    [ObservableProperty] public partial string Host { get; set; } = "localhost";
    [ObservableProperty] public partial string Port { get; set; } = "5432";
    [ObservableProperty] public partial string Database { get; set; } = "postgres";
    [ObservableProperty] public partial string Username { get; set; } = "postgres";
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial DbSslMode SslMode { get; set; } = DbSslMode.Prefer;
    [ObservableProperty] public partial string File { get; set; } = "";
    [ObservableProperty] public partial string Options { get; set; } = "";
    [ObservableProperty] public partial bool ReadOnly { get; set; }

    [ObservableProperty] public partial bool IsTesting { get; private set; }
    [ObservableProperty] public partial string TestResult { get; private set; } = "";
    [ObservableProperty] public partial bool TestFailed { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    public bool IsPostgres => Engine == DbEngine.Postgres;
    public bool IsSqlite => Engine == DbEngine.Sqlite;

    /// <summary>The connection as edited (a copy: the live one changes only when the file is re-read).</summary>
    DbConnectionModel Model()
    {
        var m = _existing is null ? new DbConnectionModel() : DatabasesViewModel.Clone(_existing);
        m.Name = Name.Trim();
        m.Engine = Engine;
        static string? Blank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        m.Host = IsPostgres ? Blank(Host) : null;
        m.Port = IsPostgres && int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null;
        m.Database = IsPostgres ? Blank(Database) : null;
        m.Username = IsPostgres ? Blank(Username) : null;
        m.SslMode = IsPostgres && SslMode != DbSslMode.Prefer ? SslMode : null;
        m.File = IsSqlite ? Blank(File) : null;
        m.Options = Blank(Options);
        m.ReadOnly = ReadOnly;
        m.Settings = Settings.Stored();
        return m;
    }

    /// <summary>The edited model, its password, and whether the password changed (so an unchanged one isn't rewritten).</summary>
    public (DbConnectionModel Model, string? Password, bool PasswordChanged) Result() => (Model(), Password, Password != (_originalPassword ?? ""));

    /// <summary>Checks the fields; the window closes with Save only when this is true.</summary>
    public bool Validate()
    {
        Error = Name.Trim().Length == 0 ? "Give the connection a name."
            : IsSqlite && File.Trim().Length == 0 ? "Pick a database file (or create one)."
            : IsPostgres && Port.Trim().Length > 0 && !int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? "The port must be a number."
            : _owner.Connections.Any(c => c.Id != _existing?.Id && string.Equals(c.Name, Name.Trim(), StringComparison.OrdinalIgnoreCase))
                ? "Another connection has this name (scripts find connections by name)." : null;
        return Error is null;
    }

    partial void OnEngineChanged(DbEngine value)
    {
        TestResult = "";
        if (Settings is not null) Settings = Settings with { Engine = value }; // the grid shows that engine's settings
    }

    [RelayCommand]
    async Task Test()
    {
        if (IsTesting) return;
        IsTesting = true;
        TestFailed = false;
        TestResult = "Connecting…";
        var model = Model();
        var target = SqlTarget.From(model, Password, _owner.Variables().Resolve, _owner.Root, Settings.ClientKeyPassphrase);
        try
        {
            var version = await Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await using var c = await SqlEngines.For(model.Engine).OpenAsync(target, null, cts.Token).ConfigureAwait(false);
                return c.ServerVersion;
            });
            TestResult = $"Connected · {SqlEngines.Name(model.Engine)} {version}";
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or TimeoutException or OperationCanceledException or ArgumentException
            or System.Net.Sockets.SocketException)
        {
            TestFailed = true;
            TestResult = ex is OperationCanceledException ? "Timed out after 15 s." : ex.Message;
        }
        finally { IsTesting = false; }
    }

    [RelayCommand]
    async Task BrowseFile()
    {
        if (await Ui.PickOpenFileAsync("SQLite database", "SQLite database (*.db;*.sqlite;*.sqlite3;*.db3)|*.db;*.sqlite;*.sqlite3;*.db3|All files|*.*") is { } path)
            UseFile(path);
    }

    [RelayCommand]
    async Task CreateFile()
    {
        if (await Ui.PickSaveFileAsync("New SQLite database", "database.db", "SQLite database (*.db)|*.db") is not { } path) return;
        try
        {
            await Task.Run(() => SqliteEngine.CreateFile(path));
            UseFile(path);
            TestFailed = false;
            TestResult = "Created an empty database.";
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException)
        {
            TestFailed = true;
            TestResult = ex.Message;
        }
    }

    /// <summary>A file inside the workspace is stored relative to it, so the connection works on every machine that syncs it.</summary>
    void UseFile(string path)
    {
        var rel = Path.GetRelativePath(_owner.Root, path);
        File = rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel) ? path : rel.Replace('\\', '/');
        if (Name.Trim().Length == 0) Name = Path.GetFileNameWithoutExtension(path);
    }
}
