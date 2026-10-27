using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Http / GraphQL request editor (with the response pane below or beside it).</summary>
public partial class RequestView : UserControl
{
    public RequestView()
    {
        InitializeComponent();
        // View-only shortcut (focus lives here, not in the view-model).
        KeyBindings.Add(new KeyBinding { Gesture = KeyGesture.Parse("Ctrl+L"), Command = new RelayCommand(FocusUrl) });
        ShortcutText.Adapt(this);
    }

    RequestTabViewModel? Vm => DataContext as RequestTabViewModel;

    /// <summary>Ctrl+L.</summary>
    public void FocusUrl()
    {
        if (this.FindControl<Control>("Url") is not { } url) return;
        // The URL box placeholder (PORT: UrlBox) isn't a TextBox yet: focus what it hosts.
        var box = url as TextBox ?? (url as ContentControl)?.Content as TextBox;
        (box ?? url).Focus();
        box?.SelectAll();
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
        if (LazyContent.Find<CodeEditor>(this, vm.BodyMode == Core.Model.BodyMode.GraphQL ? "GraphQLVars" : "JsonBody") is not { } editor) return;
        var doc = editor.Document;
        var line = Math.Clamp(vm.JsonErrorLine, 1, doc.LineCount);
        var column = Math.Clamp(vm.JsonErrorColumn, 1, doc.GetLineByNumber(line).Length + 1);
        editor.TextArea.Caret.Location = new TextLocation(line, column);
        editor.ScrollTo(line, column);
        editor.TextArea.Focus();
    }
}
