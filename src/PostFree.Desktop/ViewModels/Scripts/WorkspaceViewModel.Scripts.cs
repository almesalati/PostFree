using System.IO;
using PostFree.Core.Sql;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>The workspace's script library (<see cref="ScriptLibraryViewModel"/>) and its tabs.</summary>
public sealed partial class WorkspaceViewModel
{
    ScriptLibraryViewModel? _scripts;

    public ScriptLibraryViewModel Scripts => _scripts ??= new(this);

    /// <summary>Constructor: reads scripts/ on the pool.</summary>
    void StartScripts() => _ = Scripts.ReloadAsync();

    /// <summary>A JavaScript module of the library in its editor tab (one per file); the file is read on the pool.</summary>
    public async Task OpenScriptAsync(string path, bool select = true)
    {
        if (Tabs.OfType<ScriptFileTabViewModel>().FirstOrDefault(t => t.Path == path) is not { } tab)
        {
            string code;
            try { code = await Task.Run(() => Store.ReadScript(path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (select) _ = Ui.AlertAsync("Script library", ex.Message);
                return;
            }
            if (Tabs.OfType<ScriptFileTabViewModel>().FirstOrDefault(t => t.Path == path) is { } opened) tab = opened; // opened meanwhile
            else Tabs.Add(tab = new ScriptFileTabViewModel(this, path, code));
        }
        if (select) SelectedTab = tab;
    }

    /// <summary>A SQL script of the library in a query tab, on the connection and database it was saved with; Save writes it back.</summary>
    public async Task OpenSqlScriptAsync(string path, bool select = true)
    {
        string full;
        SavedQuery query;
        try
        {
            if (!Databases.IsLoaded) await Databases.WhenIdle; // a tab restored at startup: its connection is read first
            full = Store.ScriptFullPath(path);
            query = await Task.Run(() => WorkspaceStore.ParseQuery(File.ReadAllText(full)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (select) _ = Ui.AlertAsync("Script library", ex.Message);
            return;
        }
        if (Tabs.OfType<SqlQueryTabViewModel>().FirstOrDefault(t => string.Equals(t.Saved?.Path, full, StringComparison.Ordinal)) is { } open)
        {
            if (select) SelectedTab = open;
            return;
        }
        (query.Name, query.Path) = (Path.GetFileNameWithoutExtension(full), full);
        var (connection, database, pending) = SqlTargetFor(query);
        var tab = new SqlQueryTabViewModel(this, connection, database, query) { PendingConnectionId = pending, RestoredDatabase = pending is null ? null : database };
        Tabs.Add(tab);
        if (select) SelectedTab = tab;
    }

    /// <summary>A remote change, delete (<paramref name="content"/> null) or move of a file under scripts/; false when it isn't one.</summary>
    bool ApplyRemoteScripts(string path, string? content, string? movedTo = null)
    {
        if (!Store.IsScriptsPath(path) || !DatabasesViewModel.ApplyRemoteFile(path, content, movedTo)) return false;
        _ = Scripts.ReloadAsync();
        return true;
    }

    // Library tabs in the session by their path under scripts/: a module's editor or a SQL script's query tab. Unsaved edits are
    // asked about on exit, so only the file is kept.
    SessionTab? CaptureScriptTab(TabViewModel tab) => tab switch
    {
        ScriptFileTabViewModel s => new("script", null, null, 0, s.Path, null, null, null),
        SqlQueryTabViewModel { Saved.Path: { Length: > 0 } p } when Store.IsScriptsPath(p) => new("script", null, null, 0, Store.ScriptRelativePath(p), null, null, null),
        _ => null,
    };

    /// <summary>Reopens a library tab after the others (its file is read on the pool); always null, so the restore skips the slot.</summary>
    TabViewModel? RestoreScriptTab(SessionTab saved, bool active)
    {
        if (saved.Draft is { Length: > 0 } path) _ = ReopenAsync();
        return null;

        async Task ReopenAsync()
        {
            var shown = SelectedTab;
            if (path.EndsWith(WorkspaceStore.SqlScriptExt, StringComparison.OrdinalIgnoreCase)) await OpenSqlScriptAsync(path, select: false);
            else await OpenScriptAsync(path, select: false);
            // The tab that was in front is in front again, unless the user went to another one meanwhile.
            if (active && (shown is null || SelectedTab == shown || SelectedTab == Tabs.FirstOrDefault())
                && Tabs.FirstOrDefault(t => CaptureScriptTab(t)?.Draft == path) is { } tab) SelectedTab = tab;
        }
    }
}
