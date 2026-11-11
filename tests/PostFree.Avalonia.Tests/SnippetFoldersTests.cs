using Avalonia.Controls;
using PostFree.Core.Ssh;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Snippet folders in the menus (folder submenus, folders first) and in the snippet dialog.</summary>
public sealed class SnippetFoldersTests
{
    [Fact]
    public Task Snippet_menus_nest_by_folder_and_the_dialog_checks_the_folder() => Sta.Run(() =>
    {
        HostSnippet S(string name, string folder = "") => new() { Name = name, Command = "true", Folder = folder };
        List<HostSnippet> snippets = [S("Uptime"), S("Size", "db"), S("Vacuum", "db/backups"), S("Logs", "web")];

        var items = HostMenus.SnippetTree(snippets, s => new MenuItem { Header = s.Name }, folder => [new MenuItem { Header = "New in " + folder }]);
        static string Shape(Control c) => c is MenuItem { Items.Count: > 0 } m
            ? $"{m.Header}[{string.Join(",", m.Items.OfType<Control>().Select(Shape))}]" : c is MenuItem i ? $"{i.Header}" : "-";
        Assert.Equal("db[backups[Vacuum,-,New in db/backups],Size,-,New in db],web[Logs,-,New in web],Uptime", string.Join(",", items.Select(Shape)));

        var dialog = new SnippetDialogViewModel(null, "uptime", snippets, ["db", "db/backups", "web"], "db") { Name = "Size" };
        Assert.False(dialog.Validate()); // same name in the same folder
        dialog.Folder = " web/ ";
        Assert.True(dialog.Validate());
        Assert.Equal("web", dialog.Result().Folder);
        dialog.Folder = "../etc";
        Assert.False(dialog.Validate());
        return Task.CompletedTask;
    });
}
