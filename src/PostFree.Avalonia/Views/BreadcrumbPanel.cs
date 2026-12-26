using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;

namespace PostFree.Desktop.Views;

/// <summary>
/// One row: the folders of <see cref="Items"/>, then the children given in XAML (the name, then the description, which gets what is left).
/// With too little room the middle folders fold into a "…" button that lists them, so the collection, the parent and the name stay readable.
/// </summary>
public sealed class BreadcrumbPanel : Panel
{
    public static readonly StyledProperty<IReadOnlyList<TreeItem>?> ItemsProperty = AvaloniaProperty.Register<BreadcrumbPanel, IReadOnlyList<TreeItem>?>(nameof(Items));
    public static readonly StyledProperty<System.Windows.Input.ICommand?> CommandProperty = AvaloniaProperty.Register<BreadcrumbPanel, System.Windows.Input.ICommand?>(nameof(Command));

    /// <summary>The least the description needs to be worth showing before folders fold for it.</summary>
    const double MinDescription = 140, MinName = 60;

    readonly List<Control> _crumbs = [];
    readonly StackPanel _more;
    bool[] _shown = [];

    public BreadcrumbPanel()
    {
        ClipToBounds = true;
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            for (var i = 0; i < _crumbs.Count; i++)
                if (!_shown[i]) menu.Items.Add(new MenuItem { Header = new TextBlock { Text = Items![i].Name }, Command = Command, CommandParameter = Items[i] });
        };
        var button = new Button { Theme = AppThemes.Get("CrumbLinkTheme"), Content = "…", Flyout = menu };
        ToolTip.SetTip(button, "Show the folders between");
        AutomationProperties.SetName(button, "Hidden folders");
        _more = Crumb(button);
        Children.Add(_more);
    }

    public IReadOnlyList<TreeItem>? Items { get => GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }

    /// <summary>Runs with the clicked folder.</summary>
    public System.Windows.Input.ICommand? Command { get => GetValue(CommandProperty); set => SetValue(CommandProperty, value); }

    /// <summary>Tests: the names on screen.</summary>
    internal IEnumerable<string> ShownNames => (Items ?? []).Where((_, i) => _shown[i]).Select(i => i.Name);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ItemsProperty) return;
        Children.RemoveAll(_crumbs);
        _crumbs.Clear();
        foreach (var item in Items ?? [])
        {
            var button = new Button { Theme = AppThemes.Get("CrumbLinkTheme"), Content = new TextBlock { Text = item.Name, Theme = AppThemes.Get("CrumbTextTheme") }, CommandParameter = item };
            button.Bind(Button.CommandProperty, this.GetObservable(CommandProperty));
            ToolTip.SetTip(button, $"{item.Name}\nReveal in sidebar");
            AutomationProperties.SetName(button, item.Name);
            _crumbs.Add(Crumb(button));
        }
        Children.InsertRange(1, _crumbs);
        _shown = new bool[_crumbs.Count];
    }

    static StackPanel Crumb(Button button) => new()
    {
        Orientation = Avalonia.Layout.Orientation.Horizontal,
        Children = { button, new TextBlock { Text = "›", Theme = AppThemes.Get("CrumbSeparatorTheme") } },
    };

    Control NameBox => Children[^2];
    Control Description => Children[^1];

    protected override Size MeasureOverride(Size available)
    {
        var any = new Size(double.PositiveInfinity, available.Height);
        _more.Measure(any);
        foreach (var c in _crumbs) c.Measure(any);
        NameBox.Measure(new(Math.Max(MinName, available.Width), available.Height));

        Array.Fill(_shown, true);
        var width = _crumbs.Sum(c => c.DesiredSize.Width);
        // Room for the description only while the folders fit beside it, or some fold anyway.
        var room = available.Width - NameBox.DesiredSize.Width - MinDescription;
        // The middle folders go first, from the left; then the collection; the parent last.
        foreach (var i in Enumerable.Range(1, Math.Max(0, _crumbs.Count - 2)).Append(0).Append(_crumbs.Count - 1).Where(i => i >= 0 && i < _crumbs.Count).Distinct())
        {
            if (width + (_shown.Contains(false) ? _more.DesiredSize.Width : 0) <= room) break;
            _shown[i] = false;
            width -= _crumbs[i].DesiredSize.Width;
        }
        if (_shown.Contains(false)) width += _more.DesiredSize.Width;
        if (width + NameBox.DesiredSize.Width > available.Width) NameBox.Measure(new(Math.Max(MinName, available.Width - width), available.Height));
        Description.Measure(new(Math.Max(0, available.Width - width - NameBox.DesiredSize.Width), available.Height));
        return new(double.IsFinite(available.Width) ? available.Width : width + NameBox.DesiredSize.Width + Description.DesiredSize.Width, Children.Max(c => c.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        double x = 0;
        void Place(Control c, double width)
        {
            c.Arrange(new(x, 0, width, final.Height));
            x += width;
        }
        // Not IsVisible, which would ask for another layout pass from within this one: out of the clip, and out of the tab order.
        void Hide(Control c, bool hidden)
        {
            KeyboardNavigation.SetIsTabStop(((StackPanel)c).Children[0], !hidden);
            if (hidden) c.Arrange(new(new Point(0, -10_000), c.DesiredSize));
        }
        var fold = Array.IndexOf(_shown, false);
        Hide(_more, fold < 0);
        for (var i = 0; i < _crumbs.Count; i++)
        {
            if (i == fold) Place(_more, _more.DesiredSize.Width);
            Hide(_crumbs[i], !_shown[i]);
            if (_shown[i]) Place(_crumbs[i], _crumbs[i].DesiredSize.Width);
        }
        Place(NameBox, NameBox.DesiredSize.Width);
        Place(Description, Math.Max(0, final.Width - x));
        return final;
    }
}
