using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Interactivity;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Proxmox;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A connection's network map tab (<see cref="PveTopologyTabViewModel"/>): the map, the selected item's actions as buttons and as its context menu, the legend.</summary>
public partial class PveTopologyTabView : PveTabView
{
    PveTopologyTabViewModel? _vm;

    public PveTopologyTabView()
    {
        InitializeComponent();
        Map.ItemMenuRequested += OpenMenu;
        FillLegend();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = DataContext as PveTopologyTabViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmChanged;
        FillActions();
    }

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PveTopologyTabViewModel.Actions)) FillActions();
    }

    static Control? IconOf(string name) =>
        Enum.TryParse<Symbol>(name, out var symbol) ? new SymbolIcon { Symbol = symbol, Theme = AppThemes.Get("InlineIconTheme") } : null;

    /// <summary>The selected item's actions as buttons beside the map.</summary>
    void FillActions()
    {
        ActionsPanel.Children.Clear();
        if (_vm is null) return;
        foreach (var action in _vm.Actions)
        {
            if (action.IsSeparator)
            {
                ActionsPanel.Children.Add(new Border { Height = 6 });
                continue;
            }
            var content = new StackPanel { Theme = AppThemes.Get("IconLabelTheme") };
            if (IconOf(action.Icon) is { } icon) content.Children.Add(icon);
            content.Children.Add(new TextBlock { Text = action.Label });
            var button = new Button
            {
                Content = content, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Command = _vm.RunActionCommand, CommandParameter = action,
            };
            AutomationProperties.SetName(button, action.Label.TrimEnd('…'));
            ActionsPanel.Children.Add(button);
        }
    }

    /// <summary>The same actions as a context menu where the item was right-clicked (or below it for Shift+F10).</summary>
    void OpenMenu(string id, Point at)
    {
        if (_vm is null || _vm.Actions.Count == 0) return;
        var menu = new ContextMenu { Placement = PlacementMode.Bottom, PlacementRect = new Rect(at, new Size(1, 1)) };
        foreach (var action in _vm.Actions)
            menu.Items.Add(action.IsSeparator ? new Separator() : new MenuItem { Header = action.Label, Icon = IconOf(action.Icon), Command = _vm.RunActionCommand, CommandParameter = action });
        menu.Open(Map);
    }

    void FillLegend()
    {
        (PveTopoKind Kind, string? Type, string Label)[] kinds =
        [
            (PveTopoKind.Port, null, "Network port"), (PveTopoKind.Bond, null, "Bond"), (PveTopoKind.Vlan, null, "VLAN"), (PveTopoKind.Bridge, null, "Bridge"),
            (PveTopoKind.Vnet, null, "SDN VNet"), (PveTopoKind.Guest, "qemu", "Virtual machine"), (PveTopoKind.Guest, "lxc", "Container"),
        ];
        foreach (var (kind, type, label) in kinds)
        {
            var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
            var icon = new SymbolIcon { Symbol = PveTopologyView.SymbolOf(kind, type), Theme = AppThemes.Get("InlineIconTheme") };
            icon[!SymbolIcon.ForegroundProperty] = icon.GetResourceObservable(PveTopologyView.KindBrushKey(kind, type)).ToBinding();
            row.Children.Add(icon);
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
            Legend.Items.Add(row);
        }
    }

    void Fit_Click(object? sender, RoutedEventArgs e) => Map.Fit();
    void ZoomIn_Click(object? sender, RoutedEventArgs e) => Map.ZoomBy(1.2);
    void ZoomOut_Click(object? sender, RoutedEventArgs e) => Map.ZoomBy(1 / 1.2);

    async void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || await Ui.PickSaveFileAsync("Save network map", $"{_vm.Title}.png", "PNG image|*.png") is not { } path) return;
        var bytes = Map.RenderPng();
        await Task.Run(() => File.WriteAllBytes(path, bytes));
        Ui.Notify("Network map saved", path, UiNotice.Success);
    }
}
