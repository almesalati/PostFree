using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Http / GraphQL request editor (with the response pane below or beside it).</summary>
public partial class RequestView : UserControl
{
    public RequestView()
    {
        InitializeComponent();
        // View-only shortcut (focus lives here, not in the view-model).
        var focusUrl = new KeyBinding { Command = new RelayCommand(FocusUrl) };
        ShortcutKeys.Bind(focusUrl, AppShortcuts.FocusUrl);
        KeyBindings.Add(focusUrl);
        ShortcutText.Adapt(this);
    }

    RequestTabViewModel? Vm => DataContext as RequestTabViewModel;

    /// <summary>Ctrl+L.</summary>
    public void FocusUrl()
    {
        Url.Focus();
        Url.SelectAll();
    }

    void SendMenu_Opening(object? sender, CancelEventArgs e)
    {
        SendWithEnvironment.Items.Clear();
        if (Vm is not { } vm) return;
        foreach (var env in vm.Owner.EnvironmentOptions)
            SendWithEnvironment.Items.Add(new MenuItem
            {
                Header = env.Name,
                Command = vm.SendWithEnvironmentCommand,
                CommandParameter = env,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = env == vm.Owner.SelectedEnvironment,
            });
    }

    void SaveMenu_Opening(object? sender, CancelEventArgs e)
    {
        SaveAs.Items.Clear();
        if (Vm is not { } vm) return;
        foreach (var (label, folder) in vm.SaveTargets())
            SaveAs.Items.Add(new MenuItem { Header = label, Command = vm.SaveAsCommand, CommandParameter = folder });
        if (SaveAs.Items.Count == 0) SaveAs.Items.Add(new MenuItem { Header = "No collections", IsEnabled = false });
    }

    /// <summary>The error bar: put the caret on the reported line / position.</summary>
    void JsonError_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { JsonError: not null } vm) return;
        GoTo(LazyContent.Find<CodeEditor>(this, vm.BodyMode == Core.Model.BodyMode.GraphQL ? "GraphQLVars" : "JsonBody"), vm.JsonErrorLine, vm.JsonErrorColumn);
    }

    void ExampleJsonError_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm?.SelectedExample is { JsonError: not null } example)
            GoTo(LazyContent.Find<CodeEditor>(this, "ExampleBody"), example.JsonErrorLine, example.JsonErrorColumn);
    }

    static void GoTo(CodeEditor? editor, int line, int column)
    {
        if (editor?.Document is not { } doc) return;
        line = Math.Clamp(line, 1, doc.LineCount);
        column = Math.Clamp(column, 1, doc.GetLineByNumber(line).Length + 1);
        editor.TextArea.Caret.Location = new TextLocation(line, column);
        editor.ScrollTo(line, column);
        editor.TextArea.Focus();
    }
}
