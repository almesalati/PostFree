using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PostFree.Desktop;

/// <summary>Control and row sizes: Compact (~28px, 13px text) or Comfortable (32-36px, 14px text).</summary>
public enum Density { Compact, Comfortable }

/// <summary>Per-user app settings in <see cref="Ui.AppDataPath"/>/settings.json (%AppData%/<see cref="Ui.AppDataFolder"/> by default).</summary>
public sealed class AppSettings
{
    static readonly string DefaultPath = Path.Combine(Ui.AppDataPath, "settings.json");

    /// <summary>Where this instance saves; the app's file unless a test points it elsewhere.</summary>
    [JsonIgnore] internal string FilePath { get; set; } = DefaultPath;

    /// <summary>The app's settings, for views and view-models that persist layout (splits, sidebar sections, request layout).</summary>
    public static AppSettings? Current { get; set; }

    public List<string> RecentWorkspaces { get; set; } = [];
    /// <summary>Command paths (<c>ShellCommand.Path</c>) last run from the command palette, most recent first.</summary>
    public List<string> RecentCommands { get; set; } = [];
    /// <summary>"System", "Light" or "Dark".</summary>
    public string Theme { get; set; } = "System";

    /// <summary>Main window bounds (restored size when maximized) and state.</summary>
    public WindowPlacement? Window { get; set; }

    /// <summary>GridSplitter positions by <c>Splits.Key</c> (":c" columns, ":r" rows).</summary>
    public Dictionary<string, double[]> Splits { get; set; } = [];

    /// <summary>Control and row sizes; switch with <see cref="Ui.SetDensity"/>.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<Density>))]
    public Density Density { get; set; } = Density.Compact;

    /// <summary>Sidebar sections (Environments, History, Monitors) by name: expanded state and height.</summary>
    public Dictionary<string, SidebarSectionState> SidebarSections { get; set; } = [];

    /// <summary>Opening or switching to a tab from another collection switches the sidebar to that collection.</summary>
    public bool SidebarFollowsTab { get; set; } = true;

    /// <summary>The tab strip shows only the sidebar's collection's requests and folders (and the tabs of no collection).</summary>
    public bool TabsFollowCollection { get; set; }

    /// <summary>The workspace home shows its collections as boxes instead of a list.</summary>
    public bool CollectionsAsBoxes { get; set; }

    /// <summary>The sidebar's Environments section and the Variables tab list every collection's, not only the selected one's.</summary>
    public bool ShowAllEnvironments { get; set; }

    /// <summary>Request tabs: "Stacked" (response below) or "SideBySide" (response right).</summary>
    public string RequestLayout { get; set; } = ViewModels.RequestLayout.Stacked;

    /// <summary>Diff views: one column (inline) instead of side by side.</summary>
    public bool DiffInline { get; set; }

    /// <summary>The hosts table's hidden columns, by id.</summary>
    public List<string> HostsTableHidden { get; set; } = [];

    /// <summary>Preferences window values (General, Proxy, Scripting, Data, Themes, Keyboard).</summary>
    public Preferences Preferences { get; set; } = new();

    /// <summary>The optional assistant's provider, base URL and model. Nothing is sent anywhere until it has a model and the user asks.</summary>
    public Core.Assistant.AssistantSettings Assistant { get; set; } = new();
    /// <summary>Developer tools: pinned tool ids, saved recipes, the last tool used, and recent inputs by tool id (never of
    /// Crypto or Security tools; see ToolsViewModel).</summary>
    public List<string> ToolFavorites { get; set; } = [];
    public List<Core.Tools.ToolRecipe> ToolRecipes { get; set; } = [];
    public string? LastTool { get; set; }
    /// <summary>Export: the format picked last (an <c>ExportFormat</c> name) and the folder the last export went to.</summary>
    public string? ExportFormat { get; set; }
    public string? ExportFolder { get; set; }
    /// <summary>The tools used last, most recent first (the sidebar's Recent group).</summary>
    public List<string> RecentTools { get; set; } = [];
    public Dictionary<string, List<string>> ToolHistory { get; set; } = [];

    /// <summary>Network tools: the Host monitor's targets, and the hosts typed into Ping &amp; ports, the Network home tab and pane (most recent first).</summary>
    public List<string> MonitorHosts { get; set; } = [];
    public List<string> RecentHosts { get; set; } = [];

    /// <summary>The file browser's bookmarked folders, by host id.</summary>
    public Dictionary<string, List<string>> SftpBookmarks { get; set; } = [];

    /// <summary>Terminal tabs: the default shell, shells added by hand, history length and text size.</summary>
    public Core.Terminal.TerminalSettings Terminal { get; set; } = new();

    /// <summary>The assistant's API key as a <see cref="Core.Http.SecretProtector"/> token (DPAPI / OS keyring), never in clear.</summary>
    public string? AssistantKey { get; set; }

    // Collaboration
    public string ServerUrl { get; set; } = "http://localhost:8080";
    /// <summary>Commit author when signed out; empty = <see cref="DefaultAuthor"/>'s (see <see cref="Author"/>).</summary>
    public string GitName { get; set; } = "";
    public string GitEmail { get; set; } = "";

    /// <summary>Commit author when signed out: <see cref="GitName"/>/<see cref="GitEmail"/>, else <see cref="DefaultAuthor"/>.</summary>
    [JsonIgnore] public Core.Git.GitAuthor Author => new(
        GitName is { Length: > 0 } name ? name : DefaultAuthor.Name,
        GitEmail is { Length: > 0 } email ? email : DefaultAuthor.Email);

    /// <summary>The git config's user.name/user.email, else the OS user. Read once; <see cref="Load"/> warms it on the pool.</summary>
    public static Core.Git.GitAuthor DefaultAuthor => s_defaultAuthor.Value;
    static readonly Lazy<Core.Git.GitAuthor> s_defaultAuthor = new(() =>
    {
        var git = Core.Git.GitSync.ConfiguredAuthor();
        return new(git.Name is { Length: > 0 } n ? n : Environment.UserName, git.Email is { Length: > 0 } e ? e : $"{Environment.UserName}@localhost");
    });
    /// <summary>Local workspace root → server workspace id, for workspaces opened from or published to the server.</summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)] // keeps the case-insensitive comparer
    public Dictionary<string, Guid> ServerWorkspaces { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static AppSettings Load() => Load(DefaultPath);

    internal static AppSettings Load(string path)
    {
        try
        {
            var loaded = (File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), AppSettingsJson.Default.AppSettings) : null) ?? new();
            loaded.FilePath = path;
            // NOTE: the author used to default to the OS user and was saved as such; untouched old defaults now mean
            // "use the git config". Drop once settings files from before this change are gone.
            if (loaded.GitName == Environment.UserName && loaded.GitEmail == $"{Environment.UserName}@localhost") loaded.GitName = loaded.GitEmail = "";
            _ = DefaultAuthor; // Load runs on the pool: the git config is read here, not on the UI thread by Preferences or a commit
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new() { FilePath = path, _keepUnreadFile = true }; // unreadable settings: start fresh rather than crash
        }
    }

    /// <summary>Snapshots the settings here (they're only changed on the UI thread) and writes on the pool, so no caller waits on
    /// the disk. Writes are ordered: a burst of saves writes the newest snapshot, never an older one over it.</summary>
    public void Save() => _ = SaveAsync();

    /// <inheritdoc cref="Save"/>
    public Task SaveAsync()
    {
        var json = JsonSerializer.Serialize(this, AppSettingsJson.Default.AppSettings);
        lock (_writeGate)
        {
            _pending = json;
            return _writer = _writer.IsCompleted ? Task.Run(WritePending) : _writer.ContinueWith(_ => WritePending(), TaskScheduler.Default);
        }
    }

    /// <summary>Saves now and waits for every queued write (app exit).</summary>
    public void Flush()
    {
        Task writer;
        lock (_writeGate)
        {
            _pending = JsonSerializer.Serialize(this, AppSettingsJson.Default.AppSettings);
            writer = _writer;
        }
        writer.Wait(); // NOTE: blocks only at exit, for a write of a few KB; everything else saves without waiting.
        WritePending();
    }

    readonly Lock _writeGate = new();
    Task _writer = Task.CompletedTask;
    string? _pending;
    /// <summary>The file couldn't be read (damaged, or locked for a moment): the first save sets it aside instead of replacing it.</summary>
    bool _keepUnreadFile;

    void WritePending()
    {
        string? json;
        lock (_writeGate) (json, _pending) = (_pending, null);
        if (json is not null) Write(json);
    }

    void Write(string json)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            if (_keepUnreadFile && File.Exists(FilePath)) File.Copy(FilePath, FilePath + ".bak", overwrite: true);
            _keepUnreadFile = false;
            ViewModels.WorkspaceViewModel.WriteAtomic(FilePath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* settings are best effort */ }
    }

    const int MaxWorkspaces = 100;

    public void AddRecent(string root)
    {
        RecentWorkspaces.RemoveAll(r => string.Equals(r, root, StringComparison.OrdinalIgnoreCase));
        RecentWorkspaces.Insert(0, root);
        // The workspaces home lists them all; the recent menu shows the first ones.
        if (RecentWorkspaces.Count > MaxWorkspaces) RecentWorkspaces.RemoveRange(MaxWorkspaces, RecentWorkspaces.Count - MaxWorkspaces);
        Save();
    }
}

/// <summary>Values edited in the Preferences window. Theme, density and request layout stay on <see cref="AppSettings"/>.</summary>
public sealed class Preferences
{
    // General → Application
    public bool BulkHeaderEditor { get; set; }
    public bool RevealPasswords { get; set; }
    public int AutocompleteDelayMs { get; set; } = 300;
    /// <summary>Startup opens the last workspace; off, the workspaces home (a folder on the command line opens either way).</summary>
    public bool ReopenLastWorkspace { get; set; } = true;
    // The limits below are clamped here, so a hand-edited or imported file can't get past them either.
    /// <summary>Sent requests listed in the sidebar's History section.</summary>
    public int SidebarHistoryLimit { get; set => field = Math.Clamp(value, 10, 200); } = 50;

    // Git
    /// <summary>On: every saved change is committed a moment later. Off: changes stay uncommitted until committed from Uncommitted changes.</summary>
    public bool AutoCommit { get; set; } = true;
    /// <summary>Quiet time after the last change before it is committed.</summary>
    public int CommitDelaySeconds { get; set => field = Math.Clamp(value, 1, 600); } = 2;
    /// <summary>Time between automatic syncs with the server; 0 = never.</summary>
    public int AutoSyncSeconds { get; set => field = value <= 0 ? 0 : Math.Clamp(value, 15, 86_400); } = 60;

    // Fonts and editor, Editor
    /// <summary>Empty = the bundled JetBrains Mono; a font that isn't installed falls back to it.</summary>
    public string InterfaceFont { get; set; } = "";
    /// <summary>0 = the density's size (13 compact, 14 comfortable).</summary>
    public double InterfaceFontSize { get; set; }
    /// <summary>Code (editors, URL, key-value cells, responses). Empty = the bundled JetBrains Mono; a font that isn't installed falls back to it.</summary>
    public string EditorFont { get; set; } = "";
    public double EditorFontSize { get; set; } = 13;
    /// <summary>Off: the bundled JetBrains Mono NL (operators read literally); on: JetBrains Mono, which joins => != and the like.</summary>
    public bool FontLigatures { get; set; }
    public bool IndentWithTabs { get; set; }
    public int IndentSize { get; set; } = 2;
    public bool WrapLines { get; set; }
    public bool ShowLineNumbers { get; set; } = true;
    /// <summary>Typing an opening bracket or quote in a JSON or JavaScript editor adds the closing one.</summary>
    public bool AutoCloseBrackets { get; set; } = true;

    // Requests, Proxy
    public Core.Http.HttpOptions Http { get; set; } = new();
    public int ResponseHistoryLimit { get; set; } = Core.Storage.ResponseHistory.MaxEntries;
    /// <summary>Larger response bodies are shown raw until "Format anyway".</summary>
    // NOTE: capped at 10 MB: attaching a formatted document is one UI-thread step that grows with its lines (ResponseViewModel.FormatAnyway).
    public int FormatLimitMb { get; set => field = Math.Clamp(value, 1, 10); } = ViewModels.ResponseViewModel.LargeBody / (1024 * 1024);

    // Scripting
    public Core.Scripting.ScriptOptions Scripting { get; set; } = new();

    // SQL (a property grid page)
    public Core.Sql.SqlClientOptions Sql { get; set; } = new();

    // MCP server (Mcp.cs): off by default; the token is generated when it is first turned on.
    public bool McpEnabled { get; set; }
    public int McpPort { get; set; } = 47615;
    /// <summary>Also edit, delete and import, set variables and query databases.</summary>
    public bool McpFullAccess { get; set; }
    /// <summary>Every send or run a client starts waits for the user's OK in the app.</summary>
    public bool McpAskBeforeSend { get; set; } = true;
    public string McpToken { get; set; } = "";

    // Keyboard: Shortcut.Action → key gesture (e.g. "Ctrl+Shift+K"); absent = default keys.
    public Dictionary<string, string> KeyOverrides { get; set; } = [];
}

public sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);

public sealed record SidebarSectionState(bool Expanded, double Height);

/// <summary>Source-generated: no reflection metadata to build on the startup path.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
sealed partial class AppSettingsJson : JsonSerializerContext;
