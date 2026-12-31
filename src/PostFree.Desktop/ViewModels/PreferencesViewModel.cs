using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The Preferences window (General, Proxy, Data, Themes, Scripting, Keyboard) over <see cref="AppSettings.Preferences"/>. Every
/// change applies at once (the open workspace's <see cref="HttpEngine"/>, fonts, editors, password masks via <see cref="Ui.ApplyPreferences"/>)
/// and is saved to settings.json shortly after the last edit. Theme, density, request layout and sidebar-follows-tab stay on
/// <see cref="AppSettings"/> and go through their existing commands.
/// </summary>
public sealed partial class PreferencesViewModel : ObservableObject
{
    static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(500);
    const string JsonFilter = "JSON (*.json)|*.json|All files|*.*";

    readonly MainViewModel _main;
    readonly AppSettings _settings;
    readonly Func<Task> _save;
    IDisposable? _saveTimer;
    string _httpProxy, _httpsProxy, _noProxy;

    /// <param name="save">Writes the settings (default <see cref="AppSettings.SaveAsync"/>); tests pass their own.</param>
    public PreferencesViewModel(MainViewModel main, AppSettings settings, Func<Task>? save = null)
    {
        _main = main;
        _settings = settings;
        _save = save ?? settings.SaveAsync;
        (_httpProxy, _httpsProxy, _noProxy) = (P.Http.Proxy.Http, P.Http.Proxy.Https, P.Http.Proxy.NoProxy);
        McpStatus = Mcp.Apply(main, settings);
        main.PropertyChanged += OnMainChanged;
        P.Sql.PropertyChanged += OnSqlChanged;
    }

    void OnSqlChanged(object? sender, PropertyChangedEventArgs e) => Changed();

    /// <summary>The SQL page's property grid object.</summary>
    public Core.Sql.SqlClientOptions Sql => P.Sql;

    Preferences P => _settings.Preferences;

    /// <summary>The app-wide values a workspace's engine takes: at load (<see cref="WorkspaceViewModel"/>) and on every change.</summary>
    public static void ApplyTo(HttpEngine engine, Preferences p)
    {
        engine.Options = p.Http;
        engine.ScriptOptions = p.Scripting;
    }

    void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Workspace)) OnPropertyChanged(nameof(HasWorkspace));
        else if (e.PropertyName == nameof(MainViewModel.Theme)) RaiseTheme();
    }

    /// <summary>Applies everything now and saves after <see cref="SaveDelay"/> without further changes.</summary>
    void Changed()
    {
        Apply();
        _saveTimer?.Dispose();
        _saveTimer = Ui.StartTimer(SaveDelay, () =>
        {
            _saveTimer?.Dispose();
            _saveTimer = null;
            _ = _save();
        }, UiPriority.Background);
    }

    void Apply()
    {
        if (_main.Workspace is { } ws)
        {
            ApplyTo(ws.Engine, P);
            ws.AutoCommit = P.AutoCommit;
            ws.Sidebar.TrimHistory();
        }
        _main.ApplyAutoSync();
        Ui.ApplyPreferences(P);
        McpStatus = Mcp.Apply(_main, _settings); // a no-op unless the MCP values changed
    }

    /// <summary>Stores <paramref name="value"/> unless unchanged, then re-reads the property (a clamped value shows as stored).</summary>
    void Set<T>(T value, T current, Action<T> write, [CallerMemberName] string name = "")
    {
        if (!EqualityComparer<T>.Default.Equals(value, current))
        {
            write(value);
            Changed();
        }
        OnPropertyChanged(name);
    }

    HttpOptions Http { set => P.Http = value; }
    ProxyOptions Proxy { set => P.Http = P.Http with { Proxy = value }; }
    ScriptOptions Scripting { set => P.Scripting = value; }

    // ---- General → Application ----

    public bool BulkHeaderEditor { get => P.BulkHeaderEditor; set => Set(value, BulkHeaderEditor, v => P.BulkHeaderEditor = v); }
    public bool RevealPasswords { get => P.RevealPasswords; set => Set(value, RevealPasswords, v => P.RevealPasswords = v); }
    public int AutocompleteDelayMs { get => P.AutocompleteDelayMs; set => Set(Math.Clamp(value, 0, 5000), AutocompleteDelayMs, v => P.AutocompleteDelayMs = v); }
    public bool ReopenLastWorkspace { get => P.ReopenLastWorkspace; set => Set(value, ReopenLastWorkspace, v => P.ReopenLastWorkspace = v); }
    public int SidebarHistoryLimit { get => P.SidebarHistoryLimit; set => Set(value, SidebarHistoryLimit, v => P.SidebarHistoryLimit = v); }

    // ---- Git ----

    /// <summary>Applies to the open workspace at once (<see cref="WorkspaceViewModel.AutoCommit"/>); turning it on commits what is pending.</summary>
    public bool AutoCommit { get => P.AutoCommit; set => Set(value, AutoCommit, v => P.AutoCommit = v); }
    public int CommitDelaySeconds { get => P.CommitDelaySeconds; set => Set(value, CommitDelaySeconds, v => P.CommitDelaySeconds = v); }
    /// <summary>0 = off.</summary>
    public int AutoSyncSeconds { get => P.AutoSyncSeconds; set => Set(value, AutoSyncSeconds, v => P.AutoSyncSeconds = v); }

    /// <summary>Commit author while signed out (<see cref="ServerSession.Author"/>).</summary>
    /// <remarks>Empty = the git config's (shown as the placeholder).</remarks>
    public string GitName { get => _settings.GitName; set => Set(value.Trim(), GitName, v => _settings.GitName = v); }
    public string GitEmail { get => _settings.GitEmail; set => Set(value.Trim(), GitEmail, v => _settings.GitEmail = v); }
    public static string GitNamePlaceholder => AppSettings.DefaultAuthor.Name;
    public static string GitEmailPlaceholder => AppSettings.DefaultAuthor.Email;

    // ---- MCP server ----

    public bool McpEnabled { get => P.McpEnabled; set => Set(value, McpEnabled, v => P.McpEnabled = v); }
    public bool McpFullAccess { get => P.McpFullAccess; set => Set(value, McpFullAccess, v => P.McpFullAccess = v); }
    public bool McpAskBeforeSend { get => P.McpAskBeforeSend; set => Set(value, McpAskBeforeSend, v => P.McpAskBeforeSend = v); }
    public int McpPort { get => P.McpPort; set => Set(Math.Clamp(value, 1024, 65535), McpPort, v => P.McpPort = v); }
    /// <summary>"Listening on …", "Off" or why it could not start.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(McpSnippet))] public partial string McpStatus { get; private set; } = "";

    public static IReadOnlyList<McpClientSetup> McpClients => Mcp.Clients;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(McpSnippet))] public partial McpClientSetup McpClient { get; set; } = Mcp.Clients[0];
    /// <summary>What Copy copies, with the token hidden: Preferences can be on a shared screen.</summary>
    public string McpSnippet => SnippetWith("••••••••");
    string SnippetWith(string token) => McpClient.Snippet(Core.Mcp.McpServer.Endpoint(P.McpPort), token);

    /// <summary>The command or config entry that adds PostFree to <see cref="McpClient"/>, with the real token.</summary>
    [RelayCommand] Task CopyMcpConfig() => Ui.CopyTextAsync(SnippetWith(P.McpToken));

    /// <summary>Replaces the token: clients that have the old one are refused from now on.</summary>
    [RelayCommand]
    async Task NewMcpToken()
    {
        if (!await Ui.ConfirmAsync("New access token", "The clients you set up stop working until you remove PostFree from them and add it again with the new token.", "New token", danger: true)) return;
        P.McpToken = ""; // made and saved when the server restarts
        Changed();
    }

    public bool ResponseBesideRequest
    {
        get => RequestLayout.Current.IsSideBySide;
        set => Set(value, ResponseBesideRequest, v => RequestLayout.Current.IsSideBySide = v);
    }

    public bool SidebarFollowsTab
    {
        get => _settings.SidebarFollowsTab;
        set => Set(value, SidebarFollowsTab, v =>
        {
            if (_main.Workspace is { } ws) ws.Sidebar.FollowActiveTab = v;
            else _settings.SidebarFollowsTab = v;
        });
    }

    public bool TabsFollowCollection
    {
        get => _settings.TabsFollowCollection;
        set => Set(value, TabsFollowCollection, v =>
        {
            if (_main.Workspace is { } ws) ws.Sidebar.ScopeTabs = v;
            else _settings.TabsFollowCollection = v;
        });
    }

    public bool CollectionsAsBoxes
    {
        get => _settings.CollectionsAsBoxes;
        set => Set(value, CollectionsAsBoxes, v =>
        {
            _settings.CollectionsAsBoxes = v;
            foreach (var home in _main.Workspace?.Tabs.OfType<WorkspaceHomeViewModel>() ?? []) home.LayoutChanged();
        });
    }

    // ---- Fonts and editor ----

    /// <summary>Interface sizes; 0 = the density's (13 compact, 14 comfortable).</summary>
    public static IReadOnlyList<double> InterfaceFontSizes { get; } = [0, 11, 12, 13, 14, 15, 16, 18];
    public static IReadOnlyList<double> EditorFontSizes { get; } = [10, 11, 12, 13, 14, 15, 16, 18, 20, 24];
    public static IReadOnlyList<int> IndentSizes { get; } = [1, 2, 3, 4, 8];

    public string InterfaceFont { get => P.InterfaceFont; set => Set(value?.Trim() ?? "", InterfaceFont, v => P.InterfaceFont = v); }
    public double InterfaceFontSize { get => P.InterfaceFontSize; set => Set(value is 0 ? 0 : Math.Clamp(value, 8, 32), InterfaceFontSize, v => P.InterfaceFontSize = v); }
    public string EditorFont { get => P.EditorFont; set => Set(value?.Trim() ?? "", EditorFont, v => P.EditorFont = v); }
    public double EditorFontSize { get => P.EditorFontSize; set => Set(Math.Clamp(value, 8, 40), EditorFontSize, v => P.EditorFontSize = v); }
    public bool FontLigatures { get => P.FontLigatures; set => Set(value, FontLigatures, v => P.FontLigatures = v); }
    public bool IndentWithTabs { get => P.IndentWithTabs; set => Set(value, IndentWithTabs, v => P.IndentWithTabs = v); }
    public int IndentSize { get => P.IndentSize; set => Set(Math.Clamp(value, 1, 16), IndentSize, v => P.IndentSize = v); }
    public bool WrapLines { get => P.WrapLines; set => Set(value, WrapLines, v => P.WrapLines = v); }
    public bool ShowLineNumbers { get => P.ShowLineNumbers; set => Set(value, ShowLineNumbers, v => P.ShowLineNumbers = v); }
    public bool AutoCloseBrackets { get => P.AutoCloseBrackets; set => Set(value, AutoCloseBrackets, v => P.AutoCloseBrackets = v); }

    // ---- Requests ----

    public static IReadOnlyList<string> HttpVersions { get; } = ["Default", "1.1", "2", "3"];

    public bool ValidateCertificates { get => P.Http.ValidateCertificates; set => Set(value, ValidateCertificates, v => Http = P.Http with { ValidateCertificates = v }); }
    public bool FollowRedirects { get => P.Http.FollowRedirects; set => Set(value, FollowRedirects, v => Http = P.Http with { FollowRedirects = v }); }
    public int MaxRedirects { get => P.Http.MaxRedirects; set => Set(Math.Clamp(value, 1, 100), MaxRedirects, v => Http = P.Http with { MaxRedirects = v }); }
    /// <summary>0 = no timeout.</summary>
    public int TimeoutMs { get => P.Http.TimeoutMs; set => Set(Math.Max(0, value), TimeoutMs, v => Http = P.Http with { TimeoutMs = v }); }
    public string HttpVersion { get => P.Http.HttpVersion; set => Set(HttpVersions.Contains(value) ? value : "Default", HttpVersion, v => Http = P.Http with { HttpVersion = v }); }
    public int ResponseHistoryLimit { get => P.ResponseHistoryLimit; set => Set(Math.Clamp(value, 1, 1000), ResponseHistoryLimit, v => P.ResponseHistoryLimit = v); }
    public int FormatLimitMb { get => P.FormatLimitMb; set => Set(value, FormatLimitMb, v => P.FormatLimitMb = v); }
    /// <summary>Empty = <see cref="HttpEngine.DefaultUserAgent"/>.</summary>
    public string UserAgent { get => P.Http.UserAgent; set => Set(value ?? "", UserAgent, v => Http = P.Http with { UserAgent = v }); }
    public bool SendNoCache { get => P.Http.SendNoCache; set => Set(value, SendNoCache, v => Http = P.Http with { SendNoCache = v }); }

    // ---- Proxy ----

    public static IReadOnlyList<string> ProxyModes { get; } = ["System", "None", "Manual"];

    public string ProxyMode
    {
        get => P.Http.Proxy.Mode;
        set
        {
            Set(ProxyModes.Contains(value) ? value : "System", ProxyMode, v => Proxy = P.Http.Proxy with { Mode = v });
            OnPropertyChanged(nameof(IsManualProxy));
        }
    }

    public bool IsManualProxy => ProxyMode == "Manual";

    /// <summary>
    /// The address fields keep what was typed; only a valid value reaches the settings and the engine (Core parses it with
    /// <c>new Uri</c> on send). An empty field means no proxy for that scheme.
    /// </summary>
    public string HttpProxy
    {
        get => _httpProxy;
        set
        {
            _httpProxy = value?.Trim() ?? "";
            OnPropertyChanged(nameof(HttpProxyError));
            if (ProxyAddressError(_httpProxy) is null && _httpProxy != P.Http.Proxy.Http)
            {
                Proxy = P.Http.Proxy with { Http = _httpProxy };
                Changed();
            }
        }
    }

    public string HttpsProxy
    {
        get => _httpsProxy;
        set
        {
            _httpsProxy = value?.Trim() ?? "";
            OnPropertyChanged(nameof(HttpsProxyError));
            if (ProxyAddressError(_httpsProxy) is null && _httpsProxy != P.Http.Proxy.Https)
            {
                Proxy = P.Http.Proxy with { Https = _httpsProxy };
                Changed();
            }
        }
    }

    public string NoProxy
    {
        get => _noProxy;
        set
        {
            _noProxy = value ?? "";
            OnPropertyChanged(nameof(NoProxyError));
            if (NoProxyListError(_noProxy) is null && _noProxy != P.Http.Proxy.NoProxy)
            {
                Proxy = P.Http.Proxy with { NoProxy = _noProxy };
                Changed();
            }
        }
    }

    public string? HttpProxyError => ProxyAddressError(_httpProxy);
    public string? HttpsProxyError => ProxyAddressError(_httpsProxy);
    public string? NoProxyError => NoProxyListError(_noProxy);

    /// <summary>host:port, [ipv6]:port</summary>
    [GeneratedRegex(@"^(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9.\-_]+):(?<port>\d{1,5})$")]
    private static partial Regex HostPort();

    /// <summary>Null when <paramref name="address"/> is empty, host:port, or an http/https/socks URL with a host (no path).</summary>
    internal static string? ProxyAddressError(string address)
    {
        if (address.Length == 0) return null;
        const string message = "Use host:port (proxy.local:8080) or a URL (http://proxy.local:8080).";
        if (!address.Contains("://", StringComparison.Ordinal))
            return HostPort().Match(address) is { Success: true } m && int.Parse(m.Groups["port"].Value) is > 0 and <= 65535 ? null : message;
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "socks4" or "socks4a" or "socks5"
            && uri.Host.Length > 0 && uri.AbsolutePath == "/" && uri.Query.Length == 0 ? null : message;
    }

    /// <summary>Comma-separated hosts, *.domain or .domain; no spaces or schemes inside an entry.</summary>
    internal static string? NoProxyListError(string list) =>
        list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(e => e.Any(char.IsWhiteSpace) || e.Contains("://", StringComparison.Ordinal) || e.Contains('/')) is { } bad
            ? $"\"{bad}\" is not a host. Separate hosts with commas, e.g. localhost, 127.0.0.1, *.internal."
            : null;

    // ---- Themes ----

    public string Theme
    {
        get => _settings.Theme;
        set
        {
            if (value != _settings.Theme) _main.SetThemeCommand.Execute(value); // applies, saves and raises MainViewModel.Theme
            RaiseTheme();
        }
    }

    public bool IsSystemTheme { get => Theme == "System"; set { if (value) Theme = "System"; } }
    public bool IsLightTheme { get => Theme == "Light"; set { if (value) Theme = "Light"; } }
    public bool IsDarkTheme { get => Theme == "Dark"; set { if (value) Theme = "Dark"; } }

    void RaiseTheme()
    {
        OnPropertyChanged(nameof(Theme));
        OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
    }

    public static IReadOnlyList<Density> Densities { get; } = Enum.GetValues<Density>();

    public Density Density
    {
        get => _settings.Density;
        set
        {
            if (value != _settings.Density) _main.SetDensityCommand.Execute(value);
            OnPropertyChanged();
        }
    }

    // ---- Scripting ----

    public int ScriptTimeoutMs { get => P.Scripting.TimeoutMs; set => Set(Math.Clamp(value, 100, 600_000), ScriptTimeoutMs, v => Scripting = P.Scripting with { TimeoutMs = v }); }
    public int ScriptMemoryMb { get => P.Scripting.MemoryMb; set => Set(Math.Clamp(value, 16, 4096), ScriptMemoryMb, v => Scripting = P.Scripting with { MemoryMb = v }); }
    public int ScriptRecursionLimit { get => P.Scripting.RecursionLimit; set => Set(Math.Clamp(value, 16, 10_000), ScriptRecursionLimit, v => Scripting = P.Scripting with { RecursionLimit = v }); }
    public bool AllowSendRequest { get => P.Scripting.AllowSendRequest; set => Set(value, AllowSendRequest, v => Scripting = P.Scripting with { AllowSendRequest = v }); }
    public bool AllowFilesOutsideWorkspace { get => P.Scripting.AllowFilesOutsideWorkspace; set => Set(value, AllowFilesOutsideWorkspace, v => Scripting = P.Scripting with { AllowFilesOutsideWorkspace = v }); }
    public bool PersistToInitialValues { get => P.Scripting.PersistToInitialValues; set => Set(value, PersistToInitialValues, v => Scripting = P.Scripting with { PersistToInitialValues = v }); }
    public bool ScriptStrictMode { get => P.Scripting.StrictMode; set => Set(value, ScriptStrictMode, v => Scripting = P.Scripting with { StrictMode = v }); }

    // ---- Data ----

    public bool HasWorkspace => _main.Workspace is not null;
    public string WorkspaceName => _main.Workspace?.Name ?? "";
    public string SettingsFolder => Ui.AppDataPath;

    /// <summary>Result of the last data action ("Cookies cleared.", an error).</summary>
    [ObservableProperty] public partial string DataStatus { get; private set; } = "";

    [RelayCommand]
    async Task OpenSettingsFolder()
    {
        var folder = SettingsFolder;
        await Task.Run(() => Directory.CreateDirectory(folder));
        if (!await Ui.OpenFolderAsync(folder)) DataStatus = $"Could not open {folder}.";
    }

    [RelayCommand]
    async Task ClearResponseHistory()
    {
        if (_main.Workspace is not { } ws || !await Ui.ConfirmAsync("Clear response history",
                $"Delete every saved response of every request in \"{ws.Name}\"? This cannot be undone.", "Clear history", danger: true)) return;
        var root = ws.Workspace.Root;
        // NOTE: open request tabs keep the history list they already loaded until the request is reopened; refresh them through
        // ResponseViewModel if that shows up as confusing.
        DataStatus = await Try(() => new ResponseHistory(root).ClearAll(), "Response history cleared.");
    }

    [RelayCommand]
    async Task ClearCookies()
    {
        if (_main.Workspace is not { } ws || !await Ui.ConfirmAsync("Clear cookies",
                $"Delete every cookie stored for \"{ws.Name}\"?", "Clear cookies", danger: true)) return;
        var (cookies, root) = (ws.Engine.Cookies, ws.Workspace.Root);
        CookieJar.Clear(cookies);
        DataStatus = await Try(() => CookieJar.Save(cookies, root), "Cookies cleared.");
    }

    /// <summary>Unsaved tab drafts live in the open tabs and .postfree/session.json: Discard all reverts them (it asks first).</summary>
    [RelayCommand]
    async Task ClearDrafts()
    {
        if (_main.Workspace is not { } ws) return;
        if (ws.DirtyCount == 0)
        {
            DataStatus = "No unsaved drafts.";
            return;
        }
        await ws.DiscardAllCommand.ExecuteAsync(null);
        DataStatus = ws.DirtyCount == 0 ? "Drafts discarded." : "";
    }

    static async Task<string> Try(Action work, string done)
    {
        try
        {
            await Task.Run(work);
            return done;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    // ---- Export / import ----

    internal static string Serialize(Preferences p) => JsonSerializer.Serialize(p, AppSettingsJson.Default.Preferences);

    /// <summary>Null for text that isn't a preferences object. Missing sections get their defaults.</summary>
    internal static Preferences? Deserialize(string json)
    {
        Preferences? p;
        try { p = JsonSerializer.Deserialize(json, AppSettingsJson.Default.Preferences); }
        catch (JsonException) { return null; }
        if (p is null) return null;
        // A hand-edited file may null out a section.
        p.Http ??= new();
        if (p.Http.Proxy is null) p.Http = p.Http with { Proxy = new() };
        p.Scripting ??= new();
        p.Sql ??= new();
        p.KeyOverrides ??= [];
        p.InterfaceFont ??= "";
        p.EditorFont ??= "";
        return p;
    }

    /// <summary>After an import or <see cref="ResetAll"/> replaced the preferences: views holding their own view-model (Keyboard) rebuild it.</summary>
    public event Action? Imported;

    /// <summary>
    /// Replaces every preference with <paramref name="json"/>'s (key overrides included), applies and saves them; false when it
    /// isn't a preferences file.
    /// </summary>
    internal bool Import(string json)
    {
        if (Deserialize(json) is not { } p) return false;
        Replace(p);
        return true;
    }

    void Replace(Preferences p)
    {
        P.Sql.PropertyChanged -= OnSqlChanged;
        _settings.Preferences = p;
        p.Sql.PropertyChanged += OnSqlChanged;
        (_httpProxy, _httpsProxy, _noProxy) = (p.Http.Proxy.Http, p.Http.Proxy.Https, p.Http.Proxy.NoProxy);
        OnPropertyChanged(string.Empty);
        Changed();
        Shortcuts.AppShortcuts.NotifyKeysChanged();
        Imported?.Invoke();
    }

    /// <summary>Everything an export holds goes back to its default; theme, density, layout and commit author stay.</summary>
    [RelayCommand]
    async Task ResetAll()
    {
        if (!await Ui.ConfirmAsync("Reset preferences",
                "Every value on these pages goes back to its default, keyboard shortcuts and the MCP server included. Theme, density, layout and the commit author stay. To keep a copy, export first.",
                "Reset", danger: true)) return;
        Replace(new());
        DataStatus = "Preferences reset.";
    }

    [RelayCommand]
    async Task Export()
    {
        if (await Ui.PickSaveFileAsync("Export preferences", "postfree-preferences.json", JsonFilter) is not { } path) return;
        var json = Serialize(P);
        DataStatus = await Try(() => File.WriteAllText(path, json), $"Exported to {Path.GetFileName(path)}.");
    }

    [RelayCommand]
    async Task Import()
    {
        if (await Ui.PickOpenFileAsync("Import preferences", JsonFilter) is not { } path) return;
        string json;
        try { json = await Task.Run(() => File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DataStatus = ex.Message;
            return;
        }
        DataStatus = Import(json) ? $"Imported {Path.GetFileName(path)}." : $"{Path.GetFileName(path)} is not a PostFree preferences file.";
    }
}
