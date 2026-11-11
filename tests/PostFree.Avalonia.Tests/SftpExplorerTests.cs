using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Core.Tests;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The file explorer as a file manager, over an in-memory host: back / forward / up history that selects the folder just left,
/// natural name sort with the sort arrow, the selection line, type-to-filter, bookmarks and recent folders, typed paths (relative,
/// <c>~</c>, a file's path), a folder that can't be listed, Move, and the selection kept across a refresh.
/// </summary>
[Collection(nameof(RemoteHostsTabsTests))] // the static AppSettings.Current and Ui overrides
public sealed class SftpExplorerTests
{
    static async Task Settle(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task Until(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Waited for " + what);
            await Settle(1);
            await Task.Delay(10);
        }
    }

    static MemoryRemoteFiles Host() => new MemoryRemoteFiles { Home = "/home/me" }
        .File("/home/me/notes.txt", "hello").File("/home/me/file10.log", new string('x', 2048)).File("/home/me/file2.log", "two")
        .File("/home/me/.bashrc", "alias ll='ls -l'").File("/home/me/projects/readme.md", "# api").Dir("/home/me/projects/api")
        .File("/etc/app.conf", "port=80\n").Dir("/srv");

    static async Task<(MainWindow Window, WorkspaceViewModel Ws, AppSettings Settings, string Root)> Open()
    {
        var root = Path.Combine(DevPaths.Artifacts ?? Path.GetTempPath(), "pf-sftp-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Files");
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1300, Height = 800 };
        window.Show();
        await Settle();
        await main.OpenRecentCommand.ExecuteAsync(root);
        await Settle(4);
        return (window, main.Workspace!, settings, root);
    }

    static void Close(MainWindow window, string root)
    {
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Secondary);
        Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
        try { window.Close(); }
        finally { (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null); }
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Answers the next text prompt with <paramref name="text"/>.</summary>
    static void Answer(string text) => Ui.ContentDialogOverride = d =>
    {
        if (d.Content is StackPanel panel && panel.Children.OfType<TextBox>().FirstOrDefault() is { } box) box.Text = text;
        return Task.FromResult(FAContentDialogResult.Primary);
    };

    static async Task<(SftpTabViewModel Tab, SftpView View, ListBox List)> OpenTab(MainWindow window, WorkspaceViewModel ws, MemoryRemoteFiles remote, Guid? hostId = null)
    {
        var tab = new SftpTabViewModel(ws, "web1", hostId ?? Guid.NewGuid(), _ => Task.FromResult<IRemoteFiles>(remote));
        ws.Tabs.Add(tab);
        ws.SelectedTab = tab;
        await tab.Loading;
        await Settle(4);
        var view = window.GetVisualDescendants().OfType<SftpView>().Single(v => v.IsEffectivelyVisible);
        return (tab, view, view.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "List"));
    }

    [Fact]
    public void The_child_on_the_way_is_the_folder_to_select_after_going_up()
    {
        Assert.Equal("b", SftpTabViewModel.ChildOnTheWay("/a/b/c", "/a"));
        Assert.Equal("home", SftpTabViewModel.ChildOnTheWay("/home/me", "/"));
        Assert.Null(SftpTabViewModel.ChildOnTheWay("/a", "/a"));
        Assert.Null(SftpTabViewModel.ChildOnTheWay("/ab/c", "/a"));
        Assert.Null(SftpTabViewModel.ChildOnTheWay("/a", "/a/b"));
    }

    [Fact]
    public Task Explorer_navigates_with_history_bookmarks_and_typed_paths() => Sta.Run(async () =>
    {
        var (window, ws, settings, root) = await Open();
        try
        {
            var remote = Host();
            var (tab, view, list) = await OpenTab(window, ws, remote);

            // Folders first, then names with numbers by value (file2 before file10); the sort arrow follows the column.
            Assert.Equal(["projects", "file2.log", "file10.log", "notes.txt"], tab.Rows.Select(r => r.Name));
            Assert.Equal("ChevronUp", tab.SortGlyph);
            tab.SortCommand.Execute(FileSort.Name);
            await Until(() => tab.Rows[1].Name == "notes.txt", "the reversed sort");
            Assert.Equal("ChevronDown", tab.SortGlyph);
            tab.SortCommand.Execute(FileSort.Name);
            await Until(() => tab.Rows[1].Name == "file2.log", "the name sort");
            Assert.False(tab.IsLoading);
            Assert.False(tab.CanGoBack);

            // Into projects/api, then Up: the folder just left is selected in the list.
            await tab.OpenCommand.ExecuteAsync(tab.Rows.Single(r => r.Name == "projects"));
            await tab.OpenCommand.ExecuteAsync(tab.Rows.Single(r => r.Name == "api"));
            Assert.Equal("/home/me/projects/api", tab.CurrentPath);
            await tab.UpCommand.ExecuteAsync(null);
            Assert.Equal("/home/me/projects", tab.CurrentPath);
            Assert.Equal(["api"], tab.Selection.Select(r => r.Name));
            await Settle(3);
            Assert.Equal("api", (list.SelectedItem as FileRow)?.Name);

            // Back and forward walk the history; back to home selects projects.
            await tab.BackCommand.ExecuteAsync(null);
            Assert.Equal("/home/me/projects/api", tab.CurrentPath);
            await tab.BackCommand.ExecuteAsync(null);
            await tab.BackCommand.ExecuteAsync(null);
            Assert.Equal("/home/me", tab.CurrentPath);
            Assert.Equal(["projects"], tab.Selection.Select(r => r.Name));
            Assert.False(tab.BackCommand.CanExecute(null));
            Assert.True(tab.CanGoForward);
            await tab.ForwardCommand.ExecuteAsync(null);
            Assert.Equal("/home/me/projects", tab.CurrentPath);

            // Alt+Left from the list goes back; the folder just left gets the keyboard focus.
            await Settle(3);
            Assert.True(list.ContainerFromIndex(0)!.Focus());
            window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Alt);
            await Until(() => tab.CurrentPath == "/home/me", "Alt+Left");
            await Until(() => (window.FocusManager?.GetFocusedElement() as ListBoxItem)?.DataContext is FileRow { Name: "projects" }, "the focus on projects");
            Assert.Contains("/home/me/projects", tab.RecentFolders);

            // The selection line, kept across a refresh.
            await Settle(3);
            list.Selection.Clear();
            list.Selection.Select(tab.Rows.ToList().FindIndex(r => r.Name == "file10.log"));
            list.Selection.Select(tab.Rows.ToList().FindIndex(r => r.Name == "notes.txt"));
            Assert.Equal("2 selected · 2.0 KB", tab.SelectionText.Replace(",", ".", StringComparison.Ordinal));
            await tab.RefreshCommand.ExecuteAsync(null);
            await Settle(3);
            Assert.Equal(["file10.log", "notes.txt"], tab.Selection.Select(r => r.Name).Order());
            Assert.Equal(2, list.SelectedItems!.Count);

            // Typing in the list filters it; Esc in the filter box clears it.
            list.ContainerFromIndex(0)!.Focus();
            window.KeyTextInput("not");
            await Until(() => tab.Rows.Count == 1, "the typed filter");
            Assert.Equal("not", tab.Filter);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await Until(() => tab.Rows.Count == 4, "the cleared filter");
            window.KeyPressQwerty(PhysicalKey.H, RawInputModifiers.Control);
            await Until(() => tab.Rows.Count == 5, "Ctrl+H shows .bashrc");

            // Bookmarks: per host, kept in the settings; Ctrl+D again removes it.
            tab.ToggleBookmarkCommand.Execute(null);
            Assert.True(tab.IsBookmarked);
            Assert.Equal(["/home/me"], settings.SftpBookmarks[tab.HostId.ToString()]);
            await tab.GoToCommand.ExecuteAsync("/srv");
            Assert.False(tab.IsBookmarked);
            Assert.Equal(["/home/me"], tab.Bookmarks);
            await tab.GoToCommand.ExecuteAsync("~");
            Assert.True(tab.IsBookmarked);
            tab.ToggleBookmarkCommand.Execute(null);
            Assert.False(settings.SftpBookmarks.ContainsKey(tab.HostId.ToString()));

            // Typed paths: relative to the folder, ~/…, and a file's path opens its folder and the file.
            await tab.GoToCommand.ExecuteAsync("projects/api");
            Assert.Equal("/home/me/projects/api", tab.CurrentPath);
            await tab.GoToCommand.ExecuteAsync("../..");
            Assert.Equal("/home/me", tab.CurrentPath);
            await tab.GoToCommand.ExecuteAsync("~/projects");
            Assert.Equal("/home/me/projects", tab.CurrentPath);
            await tab.GoToCommand.ExecuteAsync("/etc/app.conf");
            Assert.Equal("/etc", tab.CurrentPath);
            Assert.Equal(["app.conf"], tab.Selection.Select(r => r.Name));
            var editor = Assert.IsType<RemoteFileTabViewModel>(ws.SelectedTab);
            await editor.Loading;
            await editor.CloseCommand.ExecuteAsync(null);
            ws.SelectedTab = tab;
            await Settle(3);

            // A folder that can't be listed: the list stays, a warning says why until dismissed.
            await tab.GoToCommand.ExecuteAsync("/nope");
            Assert.Equal("/etc", tab.CurrentPath);
            Assert.StartsWith("/nope: ", tab.FolderError);
            await Settle(2);
            Assert.Contains(view.GetVisualDescendants().OfType<FAInfoBar>(), b => b.IsEffectivelyVisible && b.Title == "Couldn't open the folder");
            tab.DismissFolderErrorCommand.Execute(null);
            Assert.False(tab.HasFolderError);

            // New folder selects it; Move (F6) takes the selection to a typed folder.
            await tab.GoToCommand.ExecuteAsync("~");
            Answer("archive");
            await tab.NewFolderCommand.ExecuteAsync(null);
            Assert.Equal(["archive"], tab.Selection.Select(r => r.Name));
            Answer("archive");
            await tab.MoveCommand.ExecuteAsync(tab.Rows.Single(r => r.Name == "file2.log"));
            Assert.True(remote.Exists("/home/me/archive/file2.log"));
            Assert.DoesNotContain(tab.Rows, r => r.Name == "file2.log");
            var alerts = 0;
            Ui.ContentDialogOverride = d =>
            {
                if (d.Content is StackPanel panel && panel.Children.OfType<TextBox>().FirstOrDefault() is { } box) box.Text = "projects/api";
                else alerts++;
                return Task.FromResult(FAContentDialogResult.Primary);
            };
            await tab.MoveCommand.ExecuteAsync(tab.Rows.Single(r => r.Name == "projects"));
            Assert.Equal(1, alerts); // a folder can't move into itself
            Assert.True(remote.Exists("/home/me/projects/api"));
            Ui.ContentDialogOverride = null;

            // The star button's menu (bookmarks, recent folders) and a row's menu, with their keys.
            tab.ToggleBookmarkCommand.Execute(null);
            var bookmarks = view.BookmarksMenu();
            Assert.Contains(bookmarks.Items.OfType<MenuItem>(), i => (string?)i.Header == "/home/me" && !i.IsEnabled); // the current folder
            Assert.Contains(bookmarks.Items.OfType<MenuItem>(), i => (string?)i.Header == "/etc" && i.IsEnabled); // a recent folder
            var menu = view.MenuFor(tab.Rows.Single(r => r.Name == "notes.txt"));
            Assert.Equal([(Key.F6, KeyModifiers.None), (Key.Enter, KeyModifiers.Alt)], menu.Items.OfType<MenuItem>().Where(i => (string?)i.Header is "Move to…" or "Permissions…")
                .Select(i => (i.InputGesture!.Key, i.InputGesture.KeyModifiers)));
            menu.Open(list);
            await Settle(3);
            menu.Close();

            await tab.CloseCommand.ExecuteAsync(null);
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            Close(window, root);
        }
    });

    /// <summary>
    /// The explorer rendered in light and dark, for a look at the layout: dotnet test --project tests/PostFree.Avalonia.Tests
    /// --filter-class "*SftpExplorerTests" -- --explicit only. Images go to artifacts/sftp-shots.
    /// </summary>
    [Fact(Explicit = true)]
    public Task Capture() => Sta.Run(async () =>
    {
        var output = Path.Combine(DevPaths.Artifacts ?? Path.GetTempPath(), "sftp-shots");
        Directory.CreateDirectory(output);
        var (window, ws, _, root) = await Open();
        try
        {
            var remote = Host().Dir("/home/me/backups").Dir("/home/me/.ssh").File("/home/me/deploy.sh", "#!/bin/sh\n", mode: 0x1ED)
                .File("/home/me/access.log", new byte[1_500_000]).File("/home/me/report-2026-10.csv", new byte[48_000]);
            for (var i = 1; i <= 12; i++) remote.File($"/home/me/data/part-{i}.parquet", new byte[i * 10_000]);
            var (tab, view, list) = await OpenTab(window, ws, remote);
            await tab.OpenCommand.ExecuteAsync(tab.Rows.Single(r => r.Name == "projects"));
            await tab.UpCommand.ExecuteAsync(null);
            tab.ToggleBookmarkCommand.Execute(null);
            tab.SortCommand.Execute(FileSort.Size);
            tab.SortCommand.Execute(FileSort.Size);
            await Settle(4);
            list.Selection.Select(tab.Rows.ToList().FindIndex(r => r.Name == "access.log"));
            list.Selection.Select(tab.Rows.ToList().FindIndex(r => r.Name == "report-2026-10.csv"));
            await tab.GoToCommand.ExecuteAsync("/root"); // the warning bar

            foreach (var theme in (ThemeVariant[])[ThemeVariant.Light, ThemeVariant.Dark])
            {
                Application.Current!.RequestedThemeVariant = theme;
                var t = theme == ThemeVariant.Dark ? "dark" : "light";
                await Settle(10);
                using (var frame = window.CaptureRenderedFrame()!) frame.Save(Path.Combine(output, $"explorer-{t}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            }
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            await tab.CloseCommand.ExecuteAsync(null);
        }
        finally { Close(window, root); }
    });
}
