using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Ansible;
using PostFree.Core.Infra;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(AnsibleBuilderTests), DisableParallelization = true)]
public sealed class AnsibleBuilderTestsCollection;

/// <summary>
/// The Ansible builder end to end in the real window: the pane, a playbook built from forms (module picker, typed fields with inline
/// errors, notify completion, a handler, a block, drag reorder), the live YAML and the file it saves, the Edit YAML escape hatch, an
/// inventory with hosts imported from the infrastructure inventory, and a run tab (its command line carries no secrets).
/// </summary>
/// <remarks>Runs alone: it sets the static AppSettings.Current and Ui overrides and shows a main window.</remarks>
[Collection(nameof(AnsibleBuilderTests))]
public sealed class AnsibleBuilderTests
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

    static async Task Until(Func<bool> done, string what, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Settle(1);
            await Task.Delay(20);
        }
        await Settle();
    }

    static T Shown<T>(Window window) where T : Visual => window.GetVisualDescendants().OfType<T>().First(v => v.IsEffectivelyVisible);

    /// <summary>Answers the next text prompt (Ui.InputAsync) with <paramref name="text"/>, and confirmations with yes.</summary>
    static void Answer(string? text) => Ui.ContentDialogOverride = dialog =>
    {
        if (text is not null && dialog.Content is StackPanel panel && panel.Children.OfType<TextBox>().FirstOrDefault() is { } box) box.Text = text;
        return Task.FromResult(FAContentDialogResult.Primary);
    };

    [Fact]
    public Task A_playbook_is_built_from_forms_saved_as_ansible_yaml_and_set_up_to_run() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-ansible-ui-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Ops");
        var store = new WorkspaceStore(root);
        store.SaveAnsible("inventory/prod.yml", "---\nall:\n  vars:\n    app_port: 8080\n  children:\n    webservers:\n      hosts:\n        web1:\n");
        new InfraStore(root).Save(new SystemItem { Name = "App VM", Kind = SystemKind.Vm, Ips = ["10.0.1.5"], Tags = ["prod"] });

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1600, Height = 1000 };
        window.Show();
        await Settle();
        await main.OpenRecentCommand.ExecuteAsync(root);
        var ws = main.Workspace!;
        await ws.Ansible.WhenIdle;
        await ws.Infra.WhenIdle;
        try
        {
            // The pane lists the inventory; a new playbook opens in the builder.
            main.TogglePanelCommand.Execute(MainViewModel.AnsiblePanel);
            await Settle(6);
            Assert.NotNull(Shown<AnsiblePaneView>(window));
            Assert.Equal(["prod"], ws.Ansible.Roots.Single(r => r.Name == "Inventories").Children.Select(n => n.Name));
            Answer("site");
            await ws.Ansible.NewPlaybookCommand.ExecuteAsync(null);
            var tab = Assert.IsType<PlaybookTabViewModel>(ws.SelectedTab);
            await Settle(6);
            Assert.NotNull(Shown<PlaybookView>(window));
            Assert.True(File.Exists(store.AnsibleFullPath("site.yml")));

            var play = tab.SelectedPlay!;
            play.Name = "Web servers";
            play.Hosts = "webservers";
            play.Become = "true";
            var port = play.Vars.Add();
            port.Key = "http_port";
            port.Value = "80";

            // Add a task: the picker searches the catalog; the form is the module's schema.
            var tasks = play.Lists[1];
            tasks.AddTaskCommand.Execute(null);
            Assert.True(tasks.Picker.IsOpen);
            tasks.Picker.Query = "apt";
            Assert.Equal("ansible.builtin.apt", tasks.Picker.Results[0].Name);
            tasks.Picker.Pick(null);
            await Settle(4);
            var editor = Assert.IsType<AnsibleTaskEditorViewModel>(tasks.Editor);
            Assert.NotNull(Shown<AnsibleTaskEditorView>(window));
            Assert.NotEmpty(Shown<AnsibleTaskEditorView>(window).GetVisualDescendants().OfType<CompletionBox>());
            editor.Name = "Install nginx";
            editor.Params.Single(p => p.Param.Name == "name").Value = "nginx";
            editor.Params.Single(p => p.Param.Name == "update_cache").Choice = "true";
            var cache = editor.Params.Single(p => p.Param.Name == "cache_valid_time");
            cache.Value = "soon";
            await Settle(); // the field's bindings don't touch the value
            Assert.Equal(("soon", "soon"), (cache.Value, AnsibleYaml.Scalar(editor.Task.GetArg("cache_valid_time"))));
            Assert.Equal("Expects a whole number", cache.Error);
            cache.Value = "3600";
            Assert.Null(cache.Error);
            editor.Notify = "restart nginx";

            // A shell task with a Jinja value, then a block moved above the first task by drag and drop.
            var shell = tasks.Append("ansible.builtin.shell");
            var shellEditor = tasks.Editor!;
            Assert.Equal("Required", shellEditor.Params.Single(p => p.Param.Name == "cmd").Error);
            Assert.True(CompletionBox.Matches("echo {{ ht", "http_port", list: false));
            shellEditor.Params.Single(p => p.Param.Name == "cmd").Value = CompletionBox.Complete("echo {{ ht", "http_port", list: false);
            shellEditor.When = "http_port is defined";
            tasks.AddBlockCommand.Execute(null);
            var block = tasks.SelectedRow!;
            Assert.True(block.IsBlock);
            tasks.Move(block, tasks.Rows[0]);
            Assert.True(tasks.Rows[0].IsBlock);
            Assert.Equal("Empty block: add or drop tasks here", tasks.Rows[1].Title);

            // The handler the task notifies.
            play.Section = 3;
            var handler = play.Lists[3].Append("ansible.builtin.service");
            var handlerEditor = play.Lists[3].Editor!;
            handlerEditor.Name = "restart nginx";
            handlerEditor.Params.Single(p => p.Param.Name == "name").Value = "nginx";
            handlerEditor.Params.Single(p => p.Param.Name == "state").Choice = "restarted";
            await Settle(4);

            // Preview, completion and validation follow the edits.
            await Until(() => tab.YamlPreview.Contains("restart nginx", StringComparison.Ordinal) && tab.Completions.Handlers.Contains("restart nginx"), "the preview and completions");
            Assert.Contains("http_port", tab.Completions.Variables);
            Assert.Contains("app_port", tab.Completions.Variables); // from the inventory
            Assert.DoesNotContain(tab.Issues, i => i.IsError);
            Assert.True(tab.IsDirty);
            tab.Save();
            await Until(() => File.ReadAllText(store.AnsibleFullPath("site.yml")).Contains("restart nginx", StringComparison.Ordinal), "the save");
            Assert.Equal("""
                ---
                - name: Web servers
                  hosts: webservers
                  become: true
                  vars:
                    http_port: 80
                  tasks:
                    - name: New block
                      block: []
                    - name: Install nginx
                      ansible.builtin.apt:
                        name: nginx
                        update_cache: true
                        cache_valid_time: 3600
                      notify: restart nginx
                    - ansible.builtin.shell: echo {{ http_port }}
                      when: http_port is defined
                  handlers:
                    - name: restart nginx
                      ansible.builtin.service:
                        name: nginx
                        state: restarted

                """.ReplaceLineEndings("\n"), File.ReadAllText(store.AnsibleFullPath("site.yml")));
            Assert.Equal("echo {{ http_port }}", AnsibleYaml.Scalar(AnsiblePlaybook.Parse(File.ReadAllText(store.AnsibleFullPath("site.yml"))).Plays[0].Tasks[2].GetArg("cmd", "cmd")));
            Assert.Same(shell, tab.Playbook.Plays[0].Tasks[2]);

            // Edit YAML: the text parses back into the builder; text that doesn't parse keeps the editor open with the error.
            tab.IsYamlMode = true;
            tab.YamlText = tab.YamlText.Replace("Install nginx", "Install the web server", StringComparison.Ordinal);
            tab.IsYamlMode = false;
            Assert.Equal("Install the web server", tab.SelectedPlay!.Lists[1].Rows.Select(r => r.Task?.Name).Single(n => n?.StartsWith("Install", StringComparison.Ordinal) == true));
            tab.IsYamlMode = true;
            tab.YamlText = "- name: [broken";
            tab.IsYamlMode = false;
            Assert.True(tab.IsYamlMode);
            Assert.NotNull(tab.YamlError);
            tab.YamlText = tab.Playbook.ToYaml();
            tab.IsYamlMode = false;
            Assert.False(tab.IsYamlMode);

            // The inventory editor imports hosts from the infrastructure inventory.
            await ws.OpenAnsibleInventoryAsync("inventory/prod.yml");
            var inventory = Assert.IsType<InventoryTabViewModel>(ws.SelectedTab);
            await Settle(6);
            Assert.NotNull(Shown<InventoryView>(window));
            Assert.Equal("webservers", inventory.SelectedGroup!.Name);
            Answer(null);
            await inventory.ImportHostsCommand.ExecuteAsync(null);
            Assert.Equal(["web1", "app-vm"], inventory.Hosts.Select(h => h.Name));
            Assert.Contains("        app-vm:\n          ansible_host: 10.0.1.5\n", inventory.Inventory.ToYaml());

            // A run tab: the command line it would start, with the passwords kept out of it.
            var run = ws.OpenAnsibleRun("site.yml");
            await Settle(6);
            Assert.NotNull(Shown<AnsibleRunView>(window));
            Assert.Equal("inventory/prod.yml", run.Inventory);
            run.Check = true;
            run.Limit = "web1";
            run.BecomePassword = "hunter2";
            Assert.Equal("ansible-playbook site.yml -i inventory/prod.yml --limit web1 --check --diff -e @become-password", run.CommandLine);
            run.SelectedRunner = run.Runners.Single(r => r.Runner is SshAnsibleRunner);
            await Until(() => run.Probe is not null, "the SSH runner's state");
            Assert.False(run.CanRun);
            Assert.StartsWith("Requires SSH hosts", run.Probe!.Summary);

            // Output as a run prints it: the log, and the results grid (task × host) with the recap.
            run.Show(["PLAY [Web servers] ****", "TASK [Gathering Facts] ****", "ok: [web1]", "fatal: [app-vm]: UNREACHABLE! => {\"msg\": \"no route\"}",
                "TASK [Install nginx] ****", "changed: [web1]", "RUNNING HANDLER [restart nginx] ****", "changed: [web1]", "PLAY RECAP ****",
                "web1 : ok=3 changed=2 unreachable=0 failed=0 skipped=0 rescued=0 ignored=0", "app-vm : ok=0 changed=0 unreachable=1 failed=0 skipped=0 rescued=0 ignored=0"]);
            run.SubTab = 1;
            await Settle(6);
            Assert.Equal(["web1", "app-vm"], run.Hosts);
            Assert.Equal(["Gathering Facts", "Install nginx", "handler · restart nginx"], run.Results.Select(r => r.Title));
            Assert.Equal("no route", run.Results[0].Cells[1].Message);
            Assert.True(run.Results[0].Cells[1].IsFailed);
            Assert.Equal(2, run.Recap.Count);
            Assert.Contains("TASK [Install nginx]", run.Log.Text);
            Assert.Contains(Shown<AnsibleRunView>(window).GetVisualDescendants().OfType<ContentControl>(), c => c.Content is "changed");
            Assert.True(await inventory.SaveForCloseAsync());
            Assert.Contains("app-vm", store.ReadAnsible("inventory/prod.yml"));
            Assert.True(await tab.SaveForCloseAsync());
            Assert.Contains(ws.CaptureSession().Tabs, t => t is { Kind: "ansible-playbook", Draft: "site.yml" });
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
