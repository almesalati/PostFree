using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Http;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

public sealed class PromptTests
{
    static readonly PromptField Otp = new("OTP", null, Secret: true, Remember: true);
    static readonly PromptField User = new("User", "admin", Secret: false, Remember: true);
    static readonly PromptField Tenant = new("Tenant", "acme", Secret: false, Remember: false);

    [Fact]
    public void Dialog_fields_start_with_the_remembered_value_else_the_default_and_never_remember_secrets()
    {
        var vm = new PromptDialogViewModel("Login", [Otp, User, Tenant], new Dictionary<string, string> { ["OTP"] = "111", ["User"] = "saeed", ["Tenant"] = "other" });

        Assert.Equal("Values for Login", vm.Title);
        Assert.Equal(["OTP", "User", "Tenant"], vm.Fields.Select(f => f.Label));
        Assert.Equal(["", "saeed", "acme"], vm.Fields.Select(f => f.Value)); // a secret or non-remember prompt ignores stored values
        Assert.Equal([true, false, false], vm.Fields.Select(f => f.IsSecret));
        Assert.Equal([false, true, false], vm.Fields.Select(f => f.CanRemember));
        Assert.True(vm.Fields[1].Remember);
        vm.Fields[0].Value = "123456";
        Assert.Equal("123456", vm.Answers["OTP"]);
    }

    [Fact]
    public Task Dialog_sends_or_cancels_and_answers_are_remembered_and_masked() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-prompt-" + Guid.NewGuid().ToString("N"));
        try
        {
            WorkspaceStore.Create(root, "prompts");
            var ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
            var main = new Window();
            main.Show();

            // Send (Enter's default button): true; the first field has focus.
            var vm = new PromptDialogViewModel("Login", [Otp, User], ws.State.PromptValues);
            var (dialog, result) = await Open(main, vm);
            Assert.Equal("Values for Login", dialog.Title);
            Assert.Same(dialog.GetVisualDescendants().OfType<TextBox>().First(), dialog.FocusManager!.GetFocusedElement());
            (vm.Fields[0].Value, vm.Fields[1].Value) = ("987654", "saeed");
            dialog.GetVisualDescendants().OfType<Button>().First(b => b.IsDefault).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.True(await result);

            // The remembered answer lands in .postfree/state.json, the secret only in the session's mask list.
            ws.ApplyAnswers(vm);
            ws.State.Flush();
            var state = LocalState.Load(root);
            Assert.Equal("saeed", state.PromptValues["User"]);
            Assert.False(state.PromptValues.ContainsKey("OTP"));
            Assert.Equal("code=•••••••• user=saeed", ws.MaskSecrets("code=987654 user=saeed"));

            // Next time: pre-filled; closing (Esc, Cancel) gives null = the send is aborted.
            vm = new PromptDialogViewModel("Login", [User], ws.State.PromptValues);
            Assert.Equal("saeed", vm.Fields[0].Value);
            (dialog, result) = await Open(main, vm);
            dialog.Close();
            Assert.Null(await result);

            // Unchecked Remember forgets the value.
            vm.Fields[0].Remember = false;
            ws.ApplyAnswers(vm);
            ws.State.Flush();
            Assert.False(LocalState.Load(root).PromptValues.ContainsKey("User"));

            // No prompts: answered at once, no dialog, nothing filled.
            var vars = new VariableContext();
            var none = ws.FillPromptsAsync(vars, "Plain", []);
            Assert.True(none.IsCompletedSuccessfully);
            Assert.True(await none);
            Assert.Empty(vars.Prompts);
            Assert.Empty(main.OwnedWindows);
            main.Close();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // git object files are read-only
        }
    });

    static async Task<(PromptDialog, Task<bool?>)> Open(Window main, PromptDialogViewModel vm)
    {
        var dialog = new PromptDialog { DataContext = vm };
        var result = dialog.ShowDialog<bool?>(main);
        await Sta.Idle(50);
        return (dialog, result);
    }
}
