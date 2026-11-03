using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Brokers;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The Message brokers pane: double-click or Enter opens a broker, F2 / Delete edit or delete it, right click: its actions.</summary>
public partial class BrokersPaneView : UserControl
{
    public BrokersPaneView()
    {
        InitializeComponent();
        List.AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
        List.DoubleTapped += (_, e) => { if (Broker(e.Source) is { } b) Vm?.OpenCommand.Execute(b); };
        List.ContextRequested += List_ContextRequested;
    }

    BrokersViewModel? Vm => DataContext as BrokersViewModel;

    static BrokerModel? Broker(object? source) => ((source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true))?.DataContext as BrokerModel;

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || List.SelectedItem is not BrokerModel b) return;
        if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e)) vm.OpenCommand.Execute(b);
        else if (e.Key == Key.F2) _ = vm.EditCommand.ExecuteAsync(b);
        else if (e.Key == Key.Delete) _ = vm.DeleteCommand.ExecuteAsync(b);
        else return;
        e.Handled = true;
    }

    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var broker = Broker(e.Source);
        if (broker is not null) vm.Selected = broker;
        var menu = new ContextMenu();
        void Add(string header, Symbol icon, ICommand command) =>
            menu.Items.Add(new MenuItem { Header = header, Command = command, CommandParameter = broker, Icon = new SymbolIcon { Symbol = icon, Theme = AppThemes.Get("InlineIconTheme") } });
        if (broker is not null)
        {
            Add("Open", Symbol.Open, vm.OpenCommand);
            Add("Edit…", Symbol.Edit, vm.EditCommand);
            Add("Copy API URL", Symbol.Link, vm.CopyApiUrlCommand);
            menu.Items.Add(new Separator());
            Add("Delete…", Symbol.Delete, vm.DeleteCommand);
            menu.Items.Add(new Separator());
        }
        Add("New broker…", Symbol.Add, vm.NewCommand);
        menu.Open(List);
        e.Handled = true;
    }
}
