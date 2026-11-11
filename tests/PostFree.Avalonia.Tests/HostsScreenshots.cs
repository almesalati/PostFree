using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The Hosts features against the docker/sshd servers (start them first: docker/sshd/compose.yaml): the pane, the passphrase prompt
/// of an encrypted key, a terminal, the file browser, the host dialog and the table, rendered headlessly in light and dark.
/// Run on demand: dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*HostsScreenshots" -- --explicit only
/// Images go to the temp folder's pf-hosts-shots.
/// </summary>
[Collection(nameof(HostsTests))] // the static AppSettings.Current and Ui overrides
public sealed class HostsScreenshots
{
    static readonly string Out = Path.Combine(Path.GetTempPath(), "pf-hosts-shots");

    static async Task Settle(int frames = 8)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(15);
        }
    }

    static async Task Until(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!done() && DateTime.UtcNow < until) await Settle(1);
    }

    static void Save(TopLevel top, string file)
    {
        using var frame = top.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(Out, file), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    static string Keys()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "PostFree.slnx"))) return Path.Combine(dir.FullName, "artifacts", "sshd");
        throw new InvalidOperationException("Run from the repo.");
    }

    [Fact(Explicit = true)]
    public Task Capture() => Sta.Run(async () =>
    {
        Directory.CreateDirectory(Out);
        var keys = Keys();
        var root = Path.Combine(Path.GetTempPath(), "pf-hosts-shots-ws-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Hosts");
        var store = new WorkspaceStore(root);
        HostGroup docker = new() { Name = "Local sshd", Seq = 0 }, prod = new() { Name = "Production", Seq = 1 };
        store.Save(docker, store.HostsPath);
        store.Save(prod, store.HostsPath);
        HostModel key = new() { Name = "sshd-key", Address = "127.0.0.1", Port = 2222, User = "dev", Auth = SshAuthKind.PrivateKey, KeyPath = Path.Combine(keys, "id_ed25519"),
            Labels = ["docker"], Environment = "dev", Os = HostOs.Linux, Seq = 0, Description = "Encrypted ed25519 key" };
        store.Save(key, docker.Path);
        store.Save(new HostModel { Name = "sshd-password", Address = "127.0.0.1", Port = 2222, User = "dev", Labels = ["docker"], Environment = "dev", Os = HostOs.Linux, Seq = 1 }, docker.Path);
        store.Save(new HostModel { Name = "internal", Address = "internal", User = "dev", Auth = SshAuthKind.PrivateKey, KeyPath = Path.Combine(keys, "id_rsa"), JumpHosts = [key.Id],
            Labels = ["docker"], Environment = "dev", Os = HostOs.Linux, Seq = 2 }, docker.Path);
        for (var i = 1; i <= 4; i++)
            store.Save(new HostModel { Name = $"web{i}", Address = $"127.255.1.{i}", User = "deploy", Labels = ["web", "nginx"], Environment = "prod", Os = HostOs.Linux, Seq = i }, prod.Path);
        store.Save(new HostModel { Name = "db1", Address = "127.255.1.9", User = "postgres", Labels = ["db"], Environment = "prod", Os = HostOs.Linux, Seq = 9 }, prod.Path);

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1440, Height = 880 };
        window.Show();
        await Settle();
        try
        {
            await main.OpenRecentCommand.ExecuteAsync(root);
            var hosts = main.Workspace!.Hosts;
            await hosts.WhenIdle;
            for (var i = 0; i < 2 && !window.GetVisualDescendants().OfType<HostsPaneView>().Any(v => v.IsEffectivelyVisible); i++)
            {
                main.TogglePanelCommand.Execute(MainViewModel.HostsPanel);
                await Settle(6);
            }
            // Answer the prompts as a user would: trust the host key, type the passphrase (once wrong), the password.
            var prompts = 0;
            Ui.ContentDialogOverride = async dialog =>
            {
                if (dialog.Content is StackPanel panel && panel.Children.OfType<TextBox>().FirstOrDefault() is { } box)
                {
                    box.Text = dialog.Title?.ToString()?.StartsWith("Unlock", StringComparison.Ordinal) == true ? prompts++ == 0 ? "wrong" : "postfree" : "dev";
                }
                await Task.Yield();
                return FAContentDialogResult.Primary;
            };

            foreach (var theme in (ThemeVariant[])[ThemeVariant.Light, ThemeVariant.Dark])
            {
                Application.Current!.RequestedThemeVariant = theme;
                var t = theme == ThemeVariant.Dark ? "dark" : "light";
                await Settle();
                Save(window, $"01-pane-{t}.png");

                var term = hosts.OpenTerminal(hosts.Hosts.First(h => h.Name == "sshd-key"));
                await Until(() => term.Session is not null || term.HasExited);
                await Settle(20);
                Save(window, $"02-terminal-{t}.png");

                var files = hosts.OpenFiles(hosts.Hosts.First(h => h.Name == "sshd-password"));
                await files.Loading;
                await Settle(10);
                Save(window, $"03-files-{t}.png");

                hosts.OpenTableTab();
                await Settle(10);
                Save(window, $"04-table-{t}.png");

                // The table's menu on a host, rendered on its own (a popup is a window of its own).
                var tableView = window.GetVisualDescendants().OfType<HostsTableView>().First(v => v.IsEffectivelyVisible);
                var grid = tableView.GetVisualDescendants().OfType<HostsTableGrid>().Single();
                var keyRow = grid.Tab!.Rows.First(r => r.Name == "sshd-key");
                grid.SelectRows([keyRow]);
                var menu = tableView.MenuFor(keyRow);
                menu.Open(grid);
                await Settle(6);
                if (TopLevel.GetTopLevel(menu) is { } popup) Save(popup, $"06-host-menu-{t}.png");
                menu.Close();

                // The Ansible pane with the samples.
                if (t == "light") await main.Workspace.Ansible.AddSamplesCommand.ExecuteAsync(null);
                main.TogglePanelCommand.Execute(MainViewModel.AnsiblePanel);
                await Settle(10);
                Save(window, $"07-ansible-{t}.png");
                main.TogglePanelCommand.Execute(MainViewModel.AnsiblePanel);
                await Settle(4);

                Ui.ShowDialogOverride = async w =>
                {
                    w.Show(window);
                    await Settle(10);
                    Save(w, $"05-host-dialog-{t}.png");
                    w.Close();
                    return false;
                };
                var edited = hosts.Hosts.First(h => h.Name == "sshd-key");
                await hosts.EditHostAsync(edited, edited.Group);
                Ui.ShowDialogOverride = null;
                await main.CloseTabsAsync(main.Workspace.Tabs);
                await Settle();
            }
        }
        finally
        {
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            try { window.Close(); }
            finally { (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null); }
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
