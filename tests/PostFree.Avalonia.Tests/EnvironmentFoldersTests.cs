using FluentAvalonia.UI.Controls;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Environment folders in the sidebar: rows, collapse, Move to, rename and ungroup a folder, and a teammate's move.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class EnvironmentFoldersTests
{
    [Fact]
    public Task Environments_group_into_folders_that_move_rename_and_ungroup() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-envs-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Envs");
        var store = new WorkspaceStore(root);
        store.CreateEnvironment(created, "Local");
        store.CreateEnvironment(created, "Frankfurt", "staging/eu");
        store.CreateEnvironment(created, "Shared", "staging");
        var (window, _, ws) = await Open(root);
        try
        {
            string[] Rows() => [.. ws.Sidebar.Environments.Select(r => new string(' ', r.Depth) + (r is SidebarEnvironmentFolder f ? f.Name + "/" : ((SidebarEnvironment)r).Name))];
            SidebarEnvironment Env(string name) => ws.Sidebar.Environments.OfType<SidebarEnvironment>().Single(e => e.Name == name);
            SidebarEnvironmentFolder Folder(string name) => ws.Sidebar.Environments.OfType<SidebarEnvironmentFolder>().Single(f => f.Name == name);
            void Answer(string text) => Ui.ContentDialogOverride = dialog =>
            {
                if (dialog.Content is Avalonia.Controls.StackPanel panel && panel.Children.OfType<Avalonia.Controls.TextBox>().FirstOrDefault() is { } box) box.Text = text;
                return Task.FromResult(FAContentDialogResult.Primary);
            };

            Assert.Equal(["staging/", " eu/", "  Frankfurt", " Shared", "Local"], Rows());
            Assert.Equal(2, Folder("staging").Count);
            Folder("staging").ToggleCommand.Execute(null);
            Assert.Equal(["staging/", "Local"], Rows());
            Folder("staging").ToggleCommand.Execute(null);

            // Move to: an existing folder, or a new one typed in.
            Assert.Equal(["Top level", "staging / eu", "New folder…"], Env("Shared").MoveTargets.Select(t => t.Label)); // not its own folder
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)Env("Local").MoveTargets.Single(t => t.Label == "staging / eu").Command!).ExecuteAsync(null);
            Assert.Equal(["staging/", " eu/", "  Frankfurt", "  Local", " Shared"], Rows());
            Answer("prod");
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)Env("Shared").MoveTargets[^1].Command!).ExecuteAsync(null);
            Assert.True(File.Exists(Path.Combine(root, "environments", "prod", "Shared" + WorkspaceStore.EnvExt)));

            // Rename a folder (its subfolders follow), then ungroup it: the environments move up a level.
            Answer("emea");
            await Folder("eu").RenameCommand.ExecuteAsync(null);
            Assert.Equal(["prod/", " Shared", "staging/", " emea/", "  Frankfurt", "  Local"], Rows());
            await Folder("staging").UngroupCommand.ExecuteAsync(null);
            Assert.Equal(["emea/", " Frankfurt", " Local", "prod/", " Shared"], Rows());
            Assert.False(Directory.Exists(Path.Combine(root, "environments", "staging")));

            // A teammate's move of an environment file is followed (realtime).
            var from = Path.Combine("environments", "prod", "Shared" + WorkspaceStore.EnvExt);
            var to = Path.Combine(root, "environments", "Shared" + WorkspaceStore.EnvExt);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            Assert.True(ws.ApplyRemoteMove(from.Replace('\\', '/'), "environments/Shared" + WorkspaceStore.EnvExt));
            Assert.Equal(["emea/", " Frankfurt", " Local", "Shared"], Rows());
            Assert.Equal("", ws.Workspace.Environments.Single(e => e.Name == "Shared").Folder);
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task A_folders_shared_variables_apply_to_its_environments_and_survive_an_ungroup() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-envs-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Envs");
        var store = new WorkspaceStore(root);
        var fra = store.CreateEnvironment(created, "Frankfurt", "staging");
        fra.Variables.Add(new Core.Model.EnvVariable { Key = "region", Value = "eu" });
        store.Save(fra);
        var (window, _, ws) = await Open(root);
        try
        {
            Ui.ContentDialogOverride = dialog =>
            {
                if (dialog.Content is Avalonia.Controls.StackPanel panel && panel.Children.OfType<Avalonia.Controls.TextBox>().FirstOrDefault() is { } box)
                    box.Text = "baseUrl: https://staging.api\nregion: any\n";
                return Task.FromResult(FAContentDialogResult.Primary);
            };
            await ws.Sidebar.Environments.OfType<SidebarEnvironmentFolder>().Single().EditVariablesCommand.ExecuteAsync(null);
            Ui.ContentDialogOverride = null;
            var env = ws.Workspace.Environments.Single();
            string? Resolved(string key)
            {
                var vars = new Core.Http.VariableContext();
                vars.AddEnvironment(env, null);
                return vars.Environment.GetValueOrDefault(key);
            }
            Assert.Equal(("https://staging.api", "eu"), (Resolved("baseUrl"), Resolved("region"))); // its own region wins
            Assert.EndsWith("2 shared variables", ws.Sidebar.Environments.OfType<SidebarEnvironmentFolder>().Single().Tip);

            // Ungroup: the folder and its variables go, but Frankfurt keeps baseUrl as its own; nothing resolves differently.
            await ws.UngroupEnvironmentFolderAsync("staging");
            Assert.Equal("", env.Folder);
            Assert.Equal(("https://staging.api", "eu"), (Resolved("baseUrl"), Resolved("region")));
            Assert.Contains(env.Variables, v => v is { Key: "baseUrl", Value: "https://staging.api" });
            Assert.False(Directory.Exists(Path.Combine(root, "environments", "staging")));
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            Close(window, root);
        }
    });
}
