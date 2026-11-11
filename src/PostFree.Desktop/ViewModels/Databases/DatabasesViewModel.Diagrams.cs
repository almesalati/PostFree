using System.IO;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Erd;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

/// <summary>Diagrams in the explorer: open (a database, a schema, a SQLite file), new model-first, save, rename and delete.</summary>
public sealed partial class DatabasesViewModel
{
    /// <summary>Writes a diagram (a snapshot the tab made) on the pool; returns it with its path and hash, or null on failure.</summary>
    public async Task<ErdDiagram?> SaveDiagramAsync(ErdDiagram diagram)
    {
        var dir = diagram.Path.Length > 0 ? Path.GetDirectoryName(diagram.Path)! : DirOf(diagram.ConnectionId is { } id ? Tree.FindConnection(id)?.Group : null);
        var ok = false;
        await Track(Locked(() => Task.Run(() =>
        {
            Owner.Store.Save(diagram, dir);
            ok = true;
        }), $"Edit diagram {diagram.Name}"));
        return ok ? diagram : null;
    }

    /// <summary>
    /// Open diagram on a connection, database or schema: the diagram file for that target (made the first time, beside the
    /// connection), in a tab.
    /// </summary>
    [RelayCommand]
    public async Task OpenDiagram(DbNode? node)
    {
        if (node?.Connection is not { } c) return;
        if (node.Kind == DbNodeKind.Diagram && node.Diagram is { } d)
        {
            Owner.OpenDiagram(d);
            return;
        }
        var database = c.Engine == DbEngine.Postgres ? node.Database ?? c.Database : null;
        List<string>? schemas = c.Engine == DbEngine.Postgres && node.Schema is { } s ? [s] : null;
        var existing = Tree.AllDiagrams().FirstOrDefault(x => x.ConnectionId == c.Id && x.Database == database && (x.Schemas ?? []).SequenceEqual(schemas ?? []));
        if (existing is not null)
        {
            Owner.OpenDiagram(existing);
            return;
        }
        var name = c.Name + (database is { Length: > 0 } && database != c.Database ? " " + database : "") + (schemas is [var one] ? " " + one : "");
        var diagram = new ErdDiagram { Name = name, ConnectionId = c.Id, Database = database, Schemas = schemas, Engine = c.Engine };
        if (await SaveDiagramAsync(diagram) is { } saved) Owner.OpenDiagram(Tree.AllDiagrams().FirstOrDefault(x => x.Id == saved.Id) ?? saved);
    }

    /// <summary>A model-first diagram (no connection): tables designed here, DDL generated for the chosen engine.</summary>
    [RelayCommand]
    public async Task NewDiagram(DbNode? node)
    {
        if (await Ui.InputAsync("New diagram", "A database design without a connection: draw tables, then generate the DDL for PostgreSQL or SQLite.",
                "Diagram name", "New diagram", "Create") is not { Length: > 0 } name) return;
        var group = node?.Group ?? (node?.Connection?.Group is { } g && g != Tree.Root ? g : null);
        var diagram = new ErdDiagram { Name = name.Trim(), Model = new ErdModel(), Engine = node?.Connection?.Engine ?? DbEngine.Postgres };
        var dir = DirOf(group);
        var ok = false;
        await Track(Locked(() => Task.Run(() =>
        {
            Owner.Store.Save(diagram, dir);
            ok = true;
        }), $"Add diagram {diagram.Name}"));
        if (ok) Owner.OpenDiagram(Tree.AllDiagrams().FirstOrDefault(x => x.Id == diagram.Id) ?? diagram);
    }

    /// <summary>Renames a diagram file (the open tab follows by id).</summary>
    Task RenameDiagramAsync(ErdDiagram d, string name) =>
        RelocateDiagramAsync(d, name, Path.GetDirectoryName((Tree.AllDiagrams().FirstOrDefault(x => x.Id == d.Id) ?? d).Path)!, $"Rename diagram {name}");

    /// <summary>Renames and/or moves a diagram file into <paramref name="dir"/> (the open tab is saved first and follows by id).</summary>
    async Task RelocateDiagramAsync(ErdDiagram d, string name, string dir, string commit)
    {
        var tab = Owner.Tabs.OfType<ErdTabViewModel>().FirstOrDefault(t => t.DiagramId == d.Id);
        if (tab is not null) await tab.SaveNowAsync();
        var path = (Tree.AllDiagrams().FirstOrDefault(x => x.Id == d.Id) ?? d).Path;
        await Track(Locked(() => Task.Run(() =>
        {
            // A copy read back from the file's own bytes: the tree's object stays as it is until the reload replaces it.
            var moved = System.Text.Json.JsonSerializer.Deserialize<ErdDiagram>(File.ReadAllBytes(path), Core.Storage.WorkspaceStore.Json)!;
            (moved.Name, moved.Path) = (name, path);
            Owner.Store.Save(moved, dir);
        }), commit));
    }
}
