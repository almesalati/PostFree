using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Sql;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>What the SQL client's context menus do: the editor's entries, the explorer's statements and connection entries.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class SqlMenusTests
{
    [Fact]
    public Task The_editor_menu_runs_formats_and_comments() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            await ws.Databases.WhenIdle;
            var tab = ws.OpenSqlQuery(null, null, null);
            var view = new SqlQueryView { DataContext = tab };
            var host = new Window { Content = view, Width = 1000, Height = 600 };
            host.Show();
            var editor = view.GetVisualDescendants().OfType<CodeEditor>().First();
            tab.Sql = "select 1;\n\n  select 2;\nselect 3;";
            var menu = new ContextMenu();
            editor.BuildMenu(menu);
            var headers = menu.Items.OfType<MenuItem>().Select(i => i.Header as string).ToList();
            Assert.Equal(["Run statement", "Run all", "Explain"], headers.Take(3));
            Assert.Equal(headers.Count, headers.Distinct().Count());

            // Lines 1 to 3, the blank one left alone; the selection ends at the start of line 4, which isn't in it.
            editor.Select(0, tab.Sql.IndexOf("select 3", StringComparison.Ordinal));
            view.ToggleComment();
            Assert.Equal("-- select 1;\n\n  -- select 2;\nselect 3;", tab.Sql);
            editor.Select(0, tab.Sql.IndexOf("select 3", StringComparison.Ordinal));
            editor.Focus(); // the keys do the same
            var keys = ShortcutKeys.Gesture(PostFree.Desktop.Shortcuts.AppShortcuts.SqlComment)!;
            editor.TextArea.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = keys.Key, KeyModifiers = keys.KeyModifiers });
            Assert.Equal("select 1;\n\n  select 2;\nselect 3;", tab.Sql);
            host.Close();
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task The_explorer_makes_statements_and_moves_the_open_query_to_a_connection() => Sta.Run(async () =>
    {
        var (root, connection) = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            var db = ws.Databases;
            await db.WhenIdle;
            db.SetPassword(connection.Id, "kept-here");
            await db.DuplicateConnectionCommand.ExecuteAsync(db.Rows.First(r => r.Kind == DbNodeKind.Connection));
            await db.WhenIdle;
            var copy = db.Connections.Single(c => c.Id != connection.Id);
            Assert.Equal((connection.Name + " copy", "kept-here"), (copy.Name, db.Password(copy)));
            Assert.DoesNotContain("kept-here", File.ReadAllText(copy.Path));
            db.SetPassword(connection.Id, null); // the file has none

            var tab = ws.OpenSqlQuery(db.Connections.Single(c => c.Id == connection.Id), null, null);
            db.UseInQueryCommand.Execute(db.Rows.First(r => r.Connection?.Id == copy.Id));
            Assert.Equal(copy.Id, tab.Connection!.Id);

            var table = new DbObject(DbObjectKind.Table, "people", "main");
            var node = new DbNode(DbNodeKind.Object, "people", "Table", null) { Connection = db.Connections.Single(c => c.Id == connection.Id), Object = table };
            db.InsertNameCommand.Execute(node);
            Assert.Equal("people", tab.Sql);
            await db.TemplateCommand.ExecuteAsync((node, SqlTemplate.Select));
            var made = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
            Assert.NotSame(tab, made);
            Assert.False(made.IsDirty);
            await made.RunAllCommand.ExecuteAsync(null);
            Assert.False(made.HasErrors, string.Join("\n", made.Messages.Select(m => m.Text)));
            Assert.True(made.Results.Single().RowCount > 0);
        }
        finally { Close(window, root); }
    });
}
