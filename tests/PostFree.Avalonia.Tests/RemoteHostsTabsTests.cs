using System.Text;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Core.Terminal;
using PostFree.Core.Tests;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(RemoteHostsTabsTests), DisableParallelization = true)]
public sealed class RemoteHostsTabsTestsCollection;

/// <summary>
/// The SSH tabs without a server: the file explorer over an in-memory host (listing, sort, hidden files, transfers with a conflict,
/// permissions, delete), editing a remote file (save, the changed-on-the-host diff, binary and large files), snippets typed into a
/// terminal with a prompted variable, a broadcast with a production confirm, and Open terminal on a host that refuses.
/// </summary>
[Collection(nameof(RemoteHostsTabsTests))] // the static AppSettings.Current and Ui overrides
public sealed class RemoteHostsTabsTests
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

    static async Task<(MainWindow Window, WorkspaceViewModel Ws, string Root)> Open(Action<WorkspaceStore>? seed = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-remote-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Remote");
        seed?.Invoke(new WorkspaceStore(root));
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1300, Height = 850 };
        window.Show();
        await Settle();
        await main.OpenRecentCommand.ExecuteAsync(root);
        await main.Workspace!.Hosts.WhenIdle;
        await Settle(4);
        return (window, main.Workspace!, root);
    }

    static void Close(MainWindow window, string root)
    {
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Secondary); // unsaved tabs: don't save
        Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
        try { window.Close(); }
        finally { (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null); }
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public Task File_explorer_lists_sorts_transfers_and_edits() => Sta.Run(async () =>
    {
        var (window, ws, root) = await Open();
        var local = Directory.CreateTempSubdirectory("pf-remote-local-").FullName;
        try
        {
            var remote = new MemoryRemoteFiles { Home = "/home/me" }
                .File("/home/me/notes.txt", "hello").File("/home/me/.bashrc", "alias ll='ls -l'").File("/home/me/big.log", new string('x', 5000))
                .Dir("/home/me/projects").File("/etc/app.conf", "port=80\n", mode: 0x1A4).File("/bin/tool", [0x7F, 0x45, 0x4C, 0x46, 0x00]);
            var tab = new SftpTabViewModel(ws, "web1", Guid.NewGuid(), _ => Task.FromResult<IRemoteFiles>(remote));
            ws.Tabs.Add(tab);
            ws.SelectedTab = tab;
            await tab.Loading;
            await Settle(4);
            var view = window.GetVisualDescendants().OfType<SftpView>().Single();

            // The home folder, folders first, dot files hidden; the breadcrumb and the tree lead there.
            Assert.Equal("/home/me", tab.CurrentPath);
            Assert.Equal(["projects", "big.log", "notes.txt"], tab.Rows.Select(r => r.Name));
            Assert.Equal(["/", "home", "me"], tab.Crumbs.Select(c => c.Name));
            Assert.Equal("me", tab.CurrentFolder?.Name);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "notes.txt" && t.IsEffectivelyVisible);
            Assert.Equal("-rw-r--r--", tab.Rows.Single(r => r.Name == "notes.txt").Permissions);
            tab.ShowHidden = true;
            await Until(() => tab.Rows.Count == 4, "the hidden file");
            tab.SortCommand.Execute(FileSort.Size);
            tab.SortCommand.Execute(FileSort.Size); // reversed: largest first
            await Until(() => tab.Rows[1].Name == "big.log", "the size sort");
            tab.Filter = "note";
            await Until(() => tab.Rows.Count == 1, "the filter");
            tab.Filter = "";

            // Cached per folder: going back and forth lists once each; Refresh lists again.
            var lists = remote.Lists;
            await tab.OpenFolderCommand.ExecuteAsync(tab.Folders.Single(f => f.Path == "/home/me/projects"));
            await tab.UpCommand.ExecuteAsync(null);
            Assert.Equal(lists + 1, remote.Lists);
            await tab.RefreshCommand.ExecuteAsync(null);
            Assert.True(remote.Lists > lists + 1);

            // Upload two files, one of them over an existing one: the conflict asks, Overwrite.
            File.WriteAllText(Path.Combine(local, "notes.txt"), "new notes");
            File.WriteAllText(Path.Combine(local, "fresh.txt"), "fresh");
            var asked = 0;
            Ui.ContentDialogOverride = d =>
            {
                asked++;
                return Task.FromResult(FAContentDialogResult.Primary);
            };
            await tab.UploadAsync([Path.Combine(local, "notes.txt"), Path.Combine(local, "fresh.txt")]);
            await tab.Queue!.WhenIdle();
            await Until(() => tab.Rows.Any(r => r.Name == "fresh.txt") && tab.Transfers.All(t => t.Status.StartsWith("Done", StringComparison.Ordinal)), "the uploads to land");
            Assert.Equal(1, asked);
            Assert.Equal("new notes", remote.Text("/home/me/notes.txt"));
            Assert.True(tab.HasTransfers);

            // Download a file to a local folder.
            var rows = await tab.DownloadAsync([tab.Rows.Single(r => r.Name == "big.log")], local);
            await tab.Queue.WhenIdle();
            Assert.Equal(5000, new FileInfo(rows[0]).Length);

            // Permissions through the dialog, then delete with a confirm.
            var notes = tab.Rows.Single(r => r.Name == "notes.txt");
            Ui.ShowDialogOverride = w =>
            {
                var chmod = Assert.IsType<ChmodDialogViewModel>(w.DataContext);
                Assert.Equal("0644", chmod.Octal);
                chmod.OwnerExecute = true;
                Assert.Equal("0744", chmod.Octal);
                chmod.Octal = "600";
                Assert.False(chmod.GroupRead);
                return Task.FromResult<bool?>(true);
            };
            await tab.ChmodCommand.ExecuteAsync(notes);
            Assert.Equal(0x180, (await remote.StatAsync("/home/me/notes.txt", TestContext.Current.CancellationToken))!.Mode);
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            await tab.DeleteCommand.ExecuteAsync(tab.Rows.Single(r => r.Name == "fresh.txt"));
            Assert.False(remote.Exists("/home/me/fresh.txt"));
            Assert.DoesNotContain(tab.Rows, r => r.Name == "fresh.txt");
            (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null);

            // Edit a file in place: the editor tab, Save, then a change on the host meanwhile shows the diff.
            await tab.GoToCommand.ExecuteAsync("/etc");
            await tab.OpenCommand.ExecuteAsync(tab.Rows.Single(r => r.Name == "app.conf"));
            var editor = Assert.IsType<RemoteFileTabViewModel>(ws.SelectedTab);
            await editor.Loading;
            await Settle(4);
            Assert.Equal("port=80\n", editor.Code);
            Assert.False(editor.IsDirty);
            Assert.Single(window.GetVisualDescendants().OfType<RemoteFileView>());
            Assert.Contains(window.GetVisualDescendants().OfType<CodeEditor>(), c => c.IsEffectivelyVisible);
            editor.Code = "port=8080\n";
            Assert.True(editor.IsDirty);
            Assert.True(await editor.SaveAsync(force: false));
            Assert.False(editor.IsDirty);
            Assert.Equal("port=8080\n", remote.Text("/etc/app.conf"));
            Assert.Equal(0x1A4, (await remote.StatAsync("/etc/app.conf", TestContext.Current.CancellationToken))!.Mode);

            remote.File("/etc/app.conf", "port=9090\n"); // a teammate on the server
            editor.Code = "port=7070\n";
            editor.Save();
            await Until(() => editor.HasConflict, "the conflict");
            Assert.True(editor.IsDirty);
            Assert.Equal("port=9090\n", remote.Text("/etc/app.conf"));
            Assert.Equal("1 line changed", editor.Conflict!.Summary);
            await Settle(3);
            Assert.Contains(window.GetVisualDescendants().OfType<DiffView>(), d => d.IsEffectivelyVisible);
            await editor.OverwriteCommand.ExecuteAsync(null);
            Assert.Equal("port=7070\n", remote.Text("/etc/app.conf"));
            Assert.False(editor.HasConflict || editor.IsDirty);

            // A binary file and a large one aren't opened as text.
            var binary = new RemoteFileTabViewModel(ws, "web1", Guid.NewGuid(), "/bin/tool", _ => Task.FromResult<IRemoteFiles>(remote));
            await binary.Loading;
            Assert.Contains("binary", binary.Problem);
            Assert.False(binary.CanOpenAnyway);
            remote.File("/var/huge.log", new byte[RemoteText.MaxSize + 1]);
            var huge = new RemoteFileTabViewModel(ws, "web1", Guid.NewGuid(), "/var/huge.log", _ => Task.FromResult<IRemoteFiles>(remote));
            await huge.Loading;
            Assert.True(huge.CanOpenAnyway);

            await editor.CloseCommand.ExecuteAsync(null);
            await tab.CloseCommand.ExecuteAsync(null);
            Assert.DoesNotContain(tab, ws.Tabs);
        }
        finally
        {
            (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null);
            Directory.Delete(local, recursive: true);
            Close(window, root);
        }
    });

    sealed class ScriptedShell : ITerminalConnection
    {
        readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        readonly StringBuilder _written = new();

        public string Written
        {
            get { lock (_written) return _written.ToString(); }
        }

        public Task<int?> Completion { get; } = new TaskCompletionSource<int?>().Task;

        public int Read(Span<byte> buffer)
        {
            if (!_output.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult() || !_output.Reader.TryRead(out var data)) return 0;
            data.CopyTo(buffer);
            return data.Length;
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            lock (_written) _written.Append(Encoding.UTF8.GetString(data));
        }

        public void Resize(int columns, int rows) { }
        public void Dispose() => _output.Writer.TryComplete();
    }

    [Fact]
    public Task Snippets_run_in_the_terminal_and_broadcast_to_hosts() => Sta.Run(async () =>
    {
        var (window, ws, root) = await Open(store =>
        {
            store.Save(new HostModel { Name = "web1", Address = "10.0.0.1", Environment = "prod" }, store.HostsPath);
            store.Save(new HostModel { Name = "web2", Address = "10.0.0.2", Environment = "prod" }, store.HostsPath);
            store.Save(new HostModel { Name = "dev1", Address = "10.0.0.3", Environment = "dev" }, store.HostsPath);
        });
        try
        {
            var hosts = ws.Hosts;
            Assert.Contains(HostActions.All, a => a.Id == HostActions.Terminal);
            Assert.Contains(HostActions.All, a => a.Id == HostActions.Files);

            // A new snippet through the dialog: a workspace file under hosts/snippets/.
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<SnippetDialogViewModel>(w.DataContext);
                (form.Name, form.Command, form.Labels) = ("Tail", "tail -n {{lines}} /var/log/syslog", "ops");
                return Task.FromResult<bool?>(form.Validate());
            };
            await hosts.NewSnippetCommand.ExecuteAsync(null);
            await hosts.WhenIdle;
            var snippet = Assert.Single(hosts.Snippets);
            Assert.True(File.Exists(Path.Combine(root, "hosts", "snippets", "Tail.snippet.json")));

            // Run in the active terminal: the missing variable is asked for, then the command is typed with Enter.
            var shell = new ScriptedShell();
            var terminal = ws.OpenTerminal("web1", _ => shell);
            await Until(() => terminal.Session is not null, "the terminal");
            Ui.ShowDialogOverride = w =>
            {
                var prompt = Assert.IsType<PromptDialogViewModel>(w.DataContext);
                Assert.Equal(["lines"], prompt.Fields.Select(f => f.Label));
                prompt.Fields[0].Value = "20";
                return Task.FromResult<bool?>(true);
            };
            await hosts.RunSnippetCommand.ExecuteAsync(snippet);
            await Until(() => shell.Written == "tail -n 20 /var/log/syslog\r", $"the typed command ({shell.Written})");
            Ui.ShowDialogOverride = null;

            // Broadcast to every host: production asks first; one host fails, rerun failed runs it alone.
            var ran = new List<string>();
            var fail = true;
            var tab = new BroadcastTabViewModel(ws, hosts, hosts.Hosts, "uptime", async (h, command, ct) =>
            {
                lock (ran) ran.Add(h.Name);
                await Task.Delay(10, ct);
                return h.Name == "web2" && fail ? new SshExecResult(2, "", "no such file") : new SshExecResult(0, $"{h.Name} up 3 days\n", "");
            });
            ws.Tabs.Add(tab);
            ws.SelectedTab = tab;
            await Settle(3);
            Assert.Single(window.GetVisualDescendants().OfType<BroadcastView>());
            var confirms = new List<string>();
            Ui.ContentDialogOverride = d =>
            {
                confirms.Add(d.Content?.ToString() ?? "");
                return Task.FromResult(confirms.Count == 1 ? FAContentDialogResult.None : FAContentDialogResult.Primary); // first: cancel
            };
            await tab.RunCommand.ExecuteAsync(null);
            Assert.Empty(ran); // cancelled at the production confirm
            await tab.RunCommand.ExecuteAsync(null);
            Assert.Contains("2 of the 3 hosts are in production", confirms[1]);
            Assert.Equal(3, ran.Count);
            Assert.Equal(["OK", "OK", "Exit 2"], tab.Rows.OrderBy(r => r.Name).Select(r => r.StateText));
            var web2 = tab.Rows.Single(r => r.Name == "web2");
            Assert.Equal((BroadcastState.Failed, (int?)2, "no such file"), (web2.State, web2.ExitCode, web2.Error));
            Assert.Equal("web1 up 3 days\n", tab.Rows.Single(r => r.Name == "web1").Output);
            Assert.Equal("2 OK · 1 failed", tab.Summary);
            tab.OnlyProblems = true;
            Assert.Equal(["web2"], tab.Visible.Select(r => r.Name));
            Assert.Contains("== web2 · Exit 2", tab.ResultsText());

            fail = false;
            ran.Clear();
            await tab.RerunFailedCommand.ExecuteAsync(null);
            Assert.Equal(["web2"], ran);
            Assert.Empty(tab.Visible);
            Assert.Equal("3 OK", tab.Summary);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Open_terminal_on_a_host_that_refuses_says_why() => Sta.Run(async () =>
    {
        var (window, ws, root) = await Open(store => store.Save(new HostModel { Name = "closed", Address = "127.0.0.1", Port = 1, User = "me" }, store.HostsPath));
        try
        {
            var host = Assert.Single(ws.Hosts.Hosts);
            var action = HostActions.For(host).First();
            Assert.Equal(HostActions.Terminal, action.Id);
            await ws.Hosts.RunActionAsync(action, host);
            var tab = Assert.IsType<TerminalTabViewModel>(ws.SelectedTab);
            Assert.Equal("closed", tab.Title);
            await Until(() => tab.HasExited, "the connect to fail");
            Assert.StartsWith("Couldn't connect to closed: Connection refused", tab.ExitMessage);
            Assert.True(tab.StartFailed); // the error bar with Try again, not the neutral Ended one
            Assert.False(tab.HasEnded);
            await tab.CloseCommand.ExecuteAsync(null);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Quick_open_finds_a_host_and_enter_connects_it() => Sta.Run(async () =>
    {
        var (window, ws, root) = await Open(store => store.Save(new HostModel { Name = "bastion-eu", Address = "127.0.0.1", Port = 1, User = "me" }, store.HostsPath));
        try
        {
            var palette = ((MainViewModel)window.DataContext!).Palette;
            palette.Open(PaletteMode.Requests);
            palette.Query = "bastion";
            await Settle(4);
            await Until(() => !palette.IsFiltering, "the ranking");
            var item = Assert.Single(palette.Items);
            Assert.Equal(("bastion-eu", "SSH", "Hosts", "me@127.0.0.1:1"), (item.Title, item.Badge, item.Detail, item.Hint));
            palette.Accept(alternate: false);
            await Until(() => ws.SelectedTab is TerminalTabViewModel, "the terminal tab");
            var tab = (TerminalTabViewModel)ws.SelectedTab!;
            await Until(() => tab.HasExited, "the connect to fail");
            await tab.CloseCommand.ExecuteAsync(null);
        }
        finally { Close(window, root); }
    });
}
