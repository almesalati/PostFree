using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

// The constructor lives in Views.xaml.cs; this part holds the request view's event handlers.
public partial class RequestView
{
    bool _bound;

    RequestTabViewModel? Vm => DataContext as RequestTabViewModel;

    void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_bound) return;
        _bound = true;
        // View-only shortcut (focus lives here, not in the view-model).
        InputBindings.Add(new KeyBinding(new RelayCommand(FocusUrl), Key.L, ModifierKeys.Control));
    }

    /// <summary>Ctrl+L.</summary>
    public void FocusUrl()
    {
        Url.Focus();
        Url.SelectAll();
    }

    void SendMenu_Opened(object sender, RoutedEventArgs e)
    {
        SendWithEnvironment.Items.Clear();
        if (Vm is not { } vm) return;
        foreach (var env in vm.Owner.EnvironmentOptions)
        {
            var item = new MenuItem
            {
                Header = env.Name,
                Command = vm.SendWithEnvironmentCommand,
                CommandParameter = env,
                IsChecked = env == vm.Owner.SelectedEnvironment,
            };
            SendWithEnvironment.Items.Add(item);
        }
    }

    void SaveMenu_Opened(object sender, RoutedEventArgs e)
    {
        SaveAs.Items.Clear();
        if (Vm is not { } vm) return;
        foreach (var (label, folder) in vm.SaveTargets())
            SaveAs.Items.Add(new MenuItem { Header = label, Command = vm.SaveAsCommand, CommandParameter = folder });
        if (SaveAs.Items.Count == 0) SaveAs.Items.Add(new MenuItem { Header = "No collections", IsEnabled = false });
    }

    /// <summary>The error bar: put the caret on the reported line / position.</summary>
    void JsonError_Click(object sender, MouseButtonEventArgs e)
    {
        if (Vm is not { JsonError: not null } vm) return;
        if (LazyContent.Find<CodeEditor>(this, vm.BodyMode == Core.Model.BodyMode.GraphQL ? "GraphQLVars" : "JsonBody") is not { } editor) return;
        var doc = editor.Document;
        var line = Math.Clamp(vm.JsonErrorLine, 1, doc.LineCount);
        var column = Math.Clamp(vm.JsonErrorColumn, 1, doc.GetLineByNumber(line).Length + 1);
        editor.TextArea.Caret.Location = new ICSharpCode.AvalonEdit.Document.TextLocation(line, column);
        editor.ScrollTo(line, column);
        editor.TextArea.Focus();
    }
}
