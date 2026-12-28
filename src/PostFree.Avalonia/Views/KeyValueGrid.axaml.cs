using System.Collections;
using System.Collections.Specialized;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Text;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Compact editable key/value rows over a list of <see cref="IKeyValueRow"/> (DataContext). <see cref="ShowFileColumn"/> adds
/// FormData's file toggle + picker; <see cref="HeaderNames"/> turns on header-name autocomplete.
/// </summary>
public partial class KeyValueGrid : UserControl
{
    public static readonly StyledProperty<bool> ShowFileColumnProperty = AvaloniaProperty.Register<KeyValueGrid, bool>(nameof(ShowFileColumn));

    public static readonly StyledProperty<IEnumerable?> HeaderNamesProperty = AvaloniaProperty.Register<KeyValueGrid, IEnumerable?>(nameof(HeaderNames));

    public static readonly DirectProperty<KeyValueGrid, string> KeyLabelProperty =
        AvaloniaProperty.RegisterDirect<KeyValueGrid, string>(nameof(KeyLabel), g => g.KeyLabel);

    public static readonly DirectProperty<KeyValueGrid, string> ValueLabelProperty =
        AvaloniaProperty.RegisterDirect<KeyValueGrid, string>(nameof(ValueLabel), g => g.ValueLabel);

    public static readonly DirectProperty<KeyValueGrid, string> ExtraLabelProperty =
        AvaloniaProperty.RegisterDirect<KeyValueGrid, string>(nameof(ExtraLabel), g => g.ExtraLabel);

    /// <summary>Shows only the rows whose key or value contains this text (case-insensitive), without the placeholder row.</summary>
    public static readonly StyledProperty<string?> FilterProperty =
        AvaloniaProperty.Register<KeyValueGrid, string?>(nameof(Filter), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    /// <summary>Set to a key: scrolls to that row, focuses its value with the text selected, then resets to null.</summary>
    public static readonly StyledProperty<string?> RevealKeyProperty =
        AvaloniaProperty.Register<KeyValueGrid, string?>(nameof(RevealKey), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    /// <summary>Rows the <see cref="Filter"/> shows; -1 without a filter.</summary>
    public static readonly DirectProperty<KeyValueGrid, int> MatchCountProperty =
        AvaloniaProperty.RegisterDirect<KeyValueGrid, int>(nameof(MatchCount), g => g.MatchCount);

    /// <summary>The placeholder row at the end of the list.</summary>
    internal static readonly KeyValueNewRow NewRowItem = new();
    static readonly EnvVarNewRow NewEnvRowItem = new();

    /// <summary>The rows are variables (the Variables tab, a collection's page): the key column says so.</summary>
    public static readonly StyledProperty<bool> IsVariablesProperty = AvaloniaProperty.Register<KeyValueGrid, bool>(nameof(IsVariables));

    public bool IsVariables
    {
        get => GetValue(IsVariablesProperty);
        set => SetValue(IsVariablesProperty, value);
    }

    IList? _rows;
    RowsWithPlaceholder? _view;
    Type _rowType = typeof(KeyValueViewModel);
    readonly DispatcherTimer _bulkApply;
    bool _loadingBulk, _autoBulk;
    string _keyLabel = "Add key", _valueLabel = "Value", _extraLabel = "Description";


    public KeyValueGrid()
    {
        InitializeComponent();
        _bulkApply = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => ApplyBulk());
        _bulkApply.Stop();
        DataContextChanged += (_, _) => Bind();
        // Tunnel: before a TextBox opens its own cut/copy/paste flyout.
        AddHandler(ContextRequestedEvent, OnContextRequested, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnCellPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        // Form-data rows check their file path with this tab's variables.
        List.ContainerPrepared += (_, e) =>
        {
            if (ShowFileColumn && e.Container.DataContext is KeyValueViewModel row) row.Resolver = ResolveVariables;
            e.Container.Classes.Set("revealed", _revealed is not null && ReferenceEquals(e.Container.DataContext, _revealed));
        };
        List.ContainerClearing += (_, e) => e.Container.Classes.Set("revealed", false);
        AddHandler(KeyDownEvent, OnCellKeyDown);
        // Focus moving to another row ends the reveal highlight.
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (_revealed is not null && (e.Source as Control)?.DataContext is { } item && !ReferenceEquals(item, _revealed)) Highlight(null);
        });
    }

    /// <summary>
    /// A cell whose text overflows shows it in full as its tooltip. Style priority: a cell's own tip (local) and the variable tip
    /// over a {{token}} (VariableHighlight, higher priority) both win over it. Secret values are never put in a tooltip.
    /// </summary>
    static void OnCellPointerMoved(object? sender, PointerEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is not { } box || !box.Classes.Contains("cell")) return;
        var secret = box.DataContext is EnvVarViewModel { Secret: true } && box.Name != "KeyBox";
        var clipped = !secret && box.FindDescendantOfType<ScrollViewer>() is { } sv && sv.Extent.Width > sv.Viewport.Width + 0.5;
        var tip = clipped ? box.Text : null;
        var frame = ClipTips.GetOrCreateValue(box);
        if (frame.Tip == tip) return;
        frame.Value?.Dispose();
        frame.Tip = tip;
        frame.Value = tip is null ? null : box.SetValue(ToolTip.TipProperty, tip, Avalonia.Data.BindingPriority.Style);
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBox, ClipTip> ClipTips = new();

    sealed class ClipTip
    {
        public string? Tip;
        public IDisposable? Value;
    }

    string ResolveVariables(string text) => VariableMenu.FindTab(this) is { } tab ? VariableMenu.Context(tab).Resolve(text) : text;

    public bool ShowFileColumn
    {
        get => GetValue(ShowFileColumnProperty);
        set => SetValue(ShowFileColumnProperty, value);
    }

    public IEnumerable? HeaderNames
    {
        get => GetValue(HeaderNamesProperty);
        set => SetValue(HeaderNamesProperty, value);
    }

    public string? Filter
    {
        get => GetValue(FilterProperty);
        set => SetValue(FilterProperty, value);
    }

    public int MatchCount { get => _matchCount; private set => SetAndRaise(MatchCountProperty, ref _matchCount, value); }
    int _matchCount = -1;

    public string? RevealKey
    {
        get => GetValue(RevealKeyProperty);
        set => SetValue(RevealKeyProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FilterProperty)
        {
            SearchMatch.SetText(this, Filter);
            ApplyFilter();
        }
        else if (change.Property == RevealKeyProperty && change.NewValue is string { Length: > 0 })
            Dispatcher.UIThread.Post(Reveal, DispatcherPriority.Loaded); // after the tab showing the grid is laid out
    }

    /// <summary>By name or value; an environment row by its current value too. A secret's values never match: the search would reveal them.</summary>
    bool Matches(IKeyValueRow r) => string.IsNullOrEmpty(Filter) || r.Key.Contains(Filter, StringComparison.OrdinalIgnoreCase)
        || r is not EnvVarViewModel { Secret: true } && (r.Value.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || r is EnvVarViewModel env && env.Current.Contains(Filter, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The filtered rows are a snapshot taken when the filter or the row list changes, not when a cell is edited, so a row being
    /// typed in stays put while its text stops matching.
    /// </summary>
    void ApplyFilter()
    {
        if (_rows is null)
        {
            MatchCount = -1;
            return;
        }
        if (string.IsNullOrEmpty(Filter))
        {
            List.ItemsSource = _view;
            MatchCount = -1;
            return;
        }
        var shown = Rows.Where(Matches).ToList();
        List.ItemsSource = shown;
        MatchCount = shown.Count;
    }

    void OnRowListChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(Filter)) ApplyFilter();
    }

    void Reveal()
    {
        if (_growing)
        {
            Dispatcher.UIThread.Post(Reveal, DispatcherPriority.Background); // a growing list rebuilds its rows and would drop the focus
            return;
        }
        var key = RevealKey;
        RevealKey = null;
        if (key is null || Rows.FirstOrDefault(r => r.Key == key) is not { } row) return;
        if (BulkToggle.IsChecked == true) BulkToggle.IsChecked = false;
        if (!Matches(row)) Filter = null;
        Highlight(row);
        FocusCell(row, "ValueBox", selectAll: true);
    }

    object? _revealed;

    /// <summary>The revealed row keeps an accent outline (the revealed class on its container) until focus moves to another row.</summary>
    void Highlight(object? row)
    {
        _revealed = row;
        foreach (var c in List.GetRealizedContainers()) c.Classes.Set("revealed", row is not null && ReferenceEquals(c.DataContext, row));
    }

    /// <summary>The row shown with the reveal highlight (tests).</summary>
    internal object? Revealed => _revealed;

    /// <summary>Up / Down in a cell: the same cell of the previous / next row shown (the placeholder row included), like a sheet.</summary>
    void OnCellKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Up or Key.Down) || e.Source is not TextBox { Name: { } field } box
            || box.FindAncestorOfType<ItemsControl>() != List || List.ItemsSource is not IList shown) return;
        var at = shown.IndexOf(box.DataContext);
        var to = at + (e.Key == Key.Down ? 1 : -1);
        if (at < 0 || to < 0 || to >= shown.Count) return;
        FocusCell(shown[to]!, field);
        e.Handled = true;
    }

    /// <summary>
    /// Replaces <paramref name="find"/> (any case) with <paramref name="with"/> in the values of the rows the filter shows (all rows
    /// without one): initial and current values of a variable, and names too when <paramref name="names"/>. Secret values are left
    /// alone, as the search never matches them. Returns the number of cells changed.
    /// </summary>
    public int Replace(string find, string with, bool names)
    {
        if (find.Length == 0 || _rows is null) return 0;
        var changed = 0;
        string Swap(string text)
        {
            var next = text.Replace(find, with, StringComparison.OrdinalIgnoreCase);
            if (next != text) changed++;
            return next;
        }
        foreach (var r in (List.ItemsSource as IEnumerable)?.OfType<IKeyValueRow>().ToList() ?? [])
        {
            if (names) r.Key = Swap(r.Key);
            if (r is EnvVarViewModel { Secret: true }) continue;
            r.Value = Swap(r.Value);
            if (r is EnvVarViewModel env) env.Current = Swap(env.Current);
        }
        return changed;
    }

    bool IsEnvironment => _rowType == typeof(EnvVarViewModel);

    public string KeyLabel { get => _keyLabel; private set => SetAndRaise(KeyLabelProperty, ref _keyLabel, value); }
    public string ValueLabel { get => _valueLabel; private set => SetAndRaise(ValueLabelProperty, ref _valueLabel, value); }
    public string ExtraLabel { get => _extraLabel; private set => SetAndRaise(ExtraLabelProperty, ref _extraLabel, value); }

    IEnumerable<IKeyValueRow> Rows => _rows?.Cast<IKeyValueRow>() ?? [];

    void Bind()
    {
        if (BulkToggle.IsChecked == true) BulkToggle.IsChecked = false; // applies to the old list
        Watch(false);
        _revealed = null;
        _rows = DataContext as IList;
        RowsChanged(null, EventArgs.Empty);
        _rowType = _rows?.GetType().GetGenericArguments().FirstOrDefault() ?? typeof(KeyValueViewModel);
        (KeyLabel, ValueLabel, ExtraLabel) = IsEnvironment ? ("Add variable", "Initial value", "Current value") : (IsVariables ? "Add variable" : "Add key", "Value", "Description");
        KeyHeader.Text = IsEnvironment || IsVariables ? "Variable" : "Key";
        // As the rows' templates: an environment's two values get the same width.
        double[] widths = IsEnvironment ? [2, 3, 3] : [1, 2, 1];
        for (var i = 0; i < widths.Length; i++) HeaderRow.ColumnDefinitions[i + 2].Width = new GridLength(widths[i], GridUnitType.Star);
        ValueHeader.Text = ValueLabel;
        ExtraHeader.Text = ExtraLabel;
        _view = _rows is null ? null : new RowsWithPlaceholder(_rows, IsEnvironment ? NewEnvRowItem : NewRowItem);
        GrowIn();
        List.ItemsSource = _view;
        ApplyFilter();
        Watch(this.IsAttachedToVisualTree());
        // Preferences → bulk editor for headers: header grids (the ones with name suggestions) open as text. Posted: HeaderNames
        // is bound after DataContext.
        if (_rows is not null && AppSettings.Current?.Preferences.BulkHeaderEditor == true)
            Dispatcher.UIThread.Post(() =>
            {
                if (HeaderNames is null || _rows is null || BulkToggle.IsChecked == true) return;
                _autoBulk = true; // opening a tab must not move focus into its header editor
                BulkToggle.IsChecked = true;
                _autoBulk = false;
            }, DispatcherPriority.Background);
    }

    /// <summary>Height added per step: about two rows. A new row (three text boxes) takes some 15 ms to build and lay out.</summary>
    const double GrowStep = 64;
    bool _growing;
    Type? _builtType;

    /// <summary>
    /// The list builds only the rows its viewport shows, so new rows come in as the viewport grows, two per dispatcher job: a screen
    /// of them in one layout froze the window for a few hundred ms. Rows already built (switching to another environment) show at once.
    /// </summary>
    void GrowIn()
    {
        var built = _builtType == _rowType ? List.GetRealizedContainers().Sum(c => c.Bounds.Height) : 0;
        _builtType = _rowType;
        if (_rows is not { Count: > 1 }) return;
        Scroller.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top; // under a MaxHeight, Stretch would centre it
        Scroller.MaxHeight = built > 0 ? built + GrowStep : GrowStep / 2; // the first step also builds the header
        if (_growing) return;
        _growing = true;
        Dispatcher.UIThread.Post(Grow, DispatcherPriority.Background);
    }

    void Grow()
    {
        if (this.IsAttachedToVisualTree() && Scroller.MaxHeight < Bounds.Height && Scroller.Extent.Height > Scroller.Viewport.Height)
        {
            Scroller.MaxHeight += GrowStep;
            Dispatcher.UIThread.Post(Grow, DispatcherPriority.Background);
            return;
        }
        _growing = false;
        Scroller.ClearValue(MaxHeightProperty);
        Scroller.ClearValue(VerticalAlignmentProperty);
    }

    bool _watching;

    /// <summary>
    /// The rows' change events are watched only while the grid is in the visual tree: the tab and its rows outlive a view that is
    /// evicted or closed, and their handlers would keep the whole view alive. Re-attached, it catches up with what changed meanwhile.
    /// </summary>
    void Watch(bool on)
    {
        if (_watching == on) return;
        _watching = on;
        if (_rows is ITrackedCollection tracked)
        {
            if (on) tracked.Changed += RowsChanged;
            else tracked.Changed -= RowsChanged;
        }
        if (_rows is INotifyCollectionChanged list)
        {
            if (on) list.CollectionChanged += OnRowListChanged;
            else list.CollectionChanged -= OnRowListChanged;
        }
        _view?.Watch(on);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_watching) return;
        Watch(true);
        RowsChanged(null, EventArgs.Empty);
        if (!string.IsNullOrEmpty(Filter)) ApplyFilter();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Watch(false);
        base.OnDetachedFromVisualTree(e);
    }

    IKeyValueRow NewRow(string key = "", string value = "", bool enabled = true)
    {
        var row = (IKeyValueRow)Activator.CreateInstance(_rowType)!;
        (row.Key, row.Value, row.Enabled) = (key, value, enabled);
        return row;
    }

    // ---- Typing into the placeholder row ----

    void NewCell_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender!;
        if (string.IsNullOrEmpty(box.Text) || _rows is null) return;
        var row = NewRow();
        switch (box.Name)
        {
            case "KeyBox": row.Key = box.Text; break;
            case "ValueBox": row.Value = box.Text; break;
            default: SetExtra(row, box.Text); break;
        }
        var field = box.Name!;
        box.Text = "";
        _rows.Add(row);
        FocusCell(row, field);
    }

    static void SetExtra(IKeyValueRow row, string text)
    {
        if (row is EnvVarViewModel env) env.Current = text;
        else if (row is KeyValueViewModel kv) kv.Description = text;
    }

    void FocusCell(object row, string field, bool selectAll = false)
    {
        List.ScrollIntoView(row);
        Dispatcher.UIThread.Post(() =>
        {
            if (List.ContainerFromItem(row) is not { } container) return;
            if (container.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.Name == field) is not { } box) return;
            box.Focus();
            if (selectAll) box.SelectAll();
            else box.CaretIndex = box.Text?.Length ?? 0;
        }, DispatcherPriority.Loaded);
    }

    // ---- Enable / disable all ----

    /// <summary>The header check box: checked when every row is enabled, unchecked when none is, indeterminate when mixed.</summary>
    void RowsChanged(object? sender, EventArgs e)
    {
        var rows = Rows.ToList();
        AllCheck.IsVisible = rows.Count > 0 && BulkToggle.IsChecked != true;
        AllCheck.IsChecked = rows.All(r => r.Enabled) ? true : rows.Any(r => r.Enabled) ? null : false;
    }

    /// <summary>Enables every row unless all are enabled already, then disables them all.</summary>
    void AllCheck_Click(object? sender, RoutedEventArgs e)
    {
        var rows = Rows.ToList();
        var enable = !rows.All(r => r.Enabled);
        foreach (var r in rows) r.Enabled = enable;
        RowsChanged(null, EventArgs.Empty); // also undoes the box's own toggle when nothing changed
    }

    // ---- Row buttons ----

    void Remove_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is IKeyValueRow row) _rows?.Remove(row);
    }

    /// <summary>The conflict sign: takes the value saved elsewhere in place of the edit.</summary>
    void TakeTheirs_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is IKeyValueRow { Theirs: { } theirs } row) row.Value = theirs;
    }

    /// <summary>The description editor's flyout, once opened.</summary>
    internal Flyout? DescriptionFlyout { get; private set; }

    /// <summary>The row's description in a Markdown editor with a preview; one editor per grid, built on first use.</summary>
    void Describe_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: KeyValueViewModel row } button) return;
        DescriptionFlyout ??= new Flyout
        {
            Content = new DescriptionEditor(),
            Placement = PlacementMode.BottomEdgeAlignedRight,
            FlyoutPresenterTheme = (ControlTheme)this.FindResource("WideFlyoutPresenterTheme")!,
        };
        ((Control)DescriptionFlyout.Content!).DataContext = row;
        DescriptionFlyout.ShowAt(button);
    }

    /// <summary>Several files: the first goes in this row, the others in new rows under the same key (multipart repeats the name).</summary>
    async void Browse_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not KeyValueViewModel row) return;
        var paths = await Ui.PickOpenFilesAsync("Choose files");
        if (paths.Count == 0) return;
        row.Value = paths[0];
        var at = _rows?.IndexOf(row) ?? -1;
        foreach (var path in paths.Skip(1))
            if (at >= 0) _rows!.Insert(++at, new KeyValueViewModel { Key = row.Key, Value = path, IsFile = true, ContentType = row.ContentType, Enabled = row.Enabled });
    }

    // ---- Drag to reorder: the grip captures the pointer; releasing over another row moves the dragged row there. ----

    IKeyValueRow? _dragRow;

    void Grip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control grip || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
        _dragRow = grip.DataContext as IKeyValueRow;
        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    void Grip_CaptureLost(object? sender, PointerCaptureLostEventArgs e) => _dragRow = null;

    void Grip_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var dragged = _dragRow;
        _dragRow = null;
        e.Pointer.Capture(null);
        if (dragged is null || _rows is null || !_rows.Contains(dragged)) return;
        // The row under the pointer (rows are Grid.row; the placeholder is Grid.newRow and means "to the end").
        var target = (List.InputHitTest(e.GetPosition(List)) as Visual)?.GetSelfAndVisualAncestors()
            .OfType<Control>().FirstOrDefault(c => c.Classes.Contains("row") || c.Classes.Contains("newRow"));
        if (target is null || ReferenceEquals(target.DataContext, dragged)) return;
        var to = target.DataContext is IKeyValueRow t ? _rows.IndexOf(t) : _rows.Count - 1;
        _rows.Remove(dragged);
        _rows.Insert(Math.Clamp(to, 0, _rows.Count), dragged);
        e.Handled = true;
    }

    // ---- Bulk edit ----

    CodeEditor? _bulkEditor;

    /// <summary>Created on first use: most grids are never bulk-edited and an editor is costly to build.</summary>
    CodeEditor BulkEditor
    {
        get
        {
            if (_bulkEditor is not null) return _bulkEditor;
            _bulkEditor = new CodeEditor { ShowLineNumbers = false, IsVisible = false };
            Grid.SetRow(_bulkEditor, 1);
            _bulkEditor.TextChanged += BulkEditor_TextChanged;
            Root.Children.Add(_bulkEditor);
            return _bulkEditor;
        }
    }

    void Bulk_Changed(object? sender, RoutedEventArgs e)
    {
        if (BulkToggle.IsChecked == true) BulkOn();
        else if (_bulkEditor is not null) BulkOff();
    }

    void BulkOn()
    {
        _loadingBulk = true;
        BulkEditor.Text = Format(Rows);
        _loadingBulk = false;
        ShowBulk(true);
        if (!_autoBulk) BulkEditor.Focus();
    }

    void BulkOff()
    {
        ApplyBulk();
        ShowBulk(false);
    }

    void ShowBulk(bool bulk)
    {
        (Scroller.IsVisible, BulkEditor.IsVisible) = (!bulk, bulk);
        KeyHeader.IsVisible = ValueHeader.IsVisible = ExtraHeader.IsVisible = !bulk;
        AllCheck.IsVisible = !bulk && Rows.Any();
        BulkHint.IsVisible = bulk;
        BulkToggle.Content = bulk ? "Key-value edit" : "Bulk edit";
    }

    void BulkEditor_TextChanged(object? sender, EventArgs e)
    {
        if (_loadingBulk) return;
        _bulkApply.Stop();
        _bulkApply.Start();
    }

    /// <summary>Text → rows. Rows are matched by key so descriptions, current values and secrets survive the round trip.</summary>
    void ApplyBulk()
    {
        _bulkApply.Stop();
        if (_rows is null || _bulkEditor is null || BulkToggle.IsChecked != true && !_bulkEditor.IsVisible) return;
        var pool = Rows.ToList();
        List<IKeyValueRow> next = [];
        foreach (var p in KeyValueText.Parse(_bulkEditor.Text))
        {
            var row = pool.Find(r => r.Key == p.Key);
            if (row is null) row = NewRow(p.Key, p.Value, p.Enabled);
            else
            {
                pool.Remove(row);
                (row.Value, row.Enabled) = (p.Value, p.Enabled);
            }
            next.Add(row);
        }
        if (next.SequenceEqual(Rows)) return;
        _rows.Clear();
        foreach (var r in next) _rows.Add(r);
    }

    // ---- Context menu ----

    void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        Control? owner = null;
        for (var v = e.Source as Visual; v is not null && v != this; v = v.GetVisualParent())
        {
            if (v == _bulkEditor) return; // the editor has its own menu
            if (v is TextBox || v is Control c && c.Classes.Contains("row")) { owner = (Control)v; break; }
        }
        if (owner is null) return;
        var menu = new ContextMenu();
        Fill(menu, owner as TextBox, owner.DataContext as IKeyValueRow);
        owner.ContextMenu = menu;
        menu.Open(owner);
        e.Handled = true;
    }

    /// <summary>Builds the row / cell menu (public for the visual check harness).</summary>
    public void Fill(ItemsControl menu, TextBox? box, IKeyValueRow? row)
    {
        var mod = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;

        static MenuItem Item(string header, Action action, KeyGesture? gesture = null, bool enabled = true)
        {
            var item = new MenuItem { Header = header, InputGesture = gesture, IsEnabled = enabled };
            item.Click += (_, _) => action();
            return item;
        }

        if (box is not null)
        {
            menu.Items.Add(Item("Cut", box.Cut, new KeyGesture(Key.X, mod), box.CanCut));
            menu.Items.Add(Item("Copy", box.Copy, new KeyGesture(Key.C, mod), box.CanCopy));
            menu.Items.Add(Item("Paste", box.Paste, new KeyGesture(Key.V, mod), box.CanPaste));
            menu.Items.Add(new Separator());
        }

        var copy = new MenuItem { Header = "Copy rows" };
        if (row is not null) copy.Items.Add(Item("Row", () => CopyText(Format([row]).TrimEnd())));
        copy.Items.Add(Item("All as JSON", () => CopyText(AsJson())));
        copy.Items.Add(Item("All as key: value", () => CopyText(Format(Rows))));
        // What a request uses: an environment row's current value when set, else its initial value.
        copy.Items.Add(Item("All as .env", () => CopyText(KeyValueText.FormatDotEnv(Rows.Select(r => new KeyValue
        {
            Key = r.Key, Enabled = r.Enabled, Value = r is EnvVarViewModel { Current.Length: > 0 } env ? env.Current : r.Value,
        })))));
        menu.Items.Add(copy);
        // NOTE: always enabled; the clipboard is async in Avalonia, so an empty clipboard is found on click (and pastes nothing).
        menu.Items.Add(Item("Paste rows", () => _ = PasteRowsAsync(row)));
        if (row is not null)
        {
            if (row.Key.Length > 0) menu.Items.Add(Item("Copy as {{" + row.Key + "}}", () => CopyText("{{" + row.Key + "}}")));
            menu.Items.Add(Item("Duplicate row", () => _rows?.Insert(_rows.IndexOf(row) + 1, Duplicate(row))));
            menu.Items.Add(Item(row.Enabled ? "Disable row" : "Enable row", () => row.Enabled = !row.Enabled));
            menu.Items.Add(Item("Delete row", () => _rows?.Remove(row)));
        }
        menu.Items.Add(Item("Sort by name", SortByName, enabled: Rows.Skip(1).Any()));
        // Variable editors (environments, globals, collection variables): rename it and every use of it.
        if (row is { Key.Length: > 0 } && VariableMenu.FindTab(this) is (EnvironmentsTabViewModel or FolderTabViewModel) and { } tab)
            menu.Items.Add(Item("Rename everywhere…", () => _ = tab.RenameVariableEverywhereAsync(row.Key)));
        if (IsEnvironment)
        {
            // Postman's persist / reset: current values (this machine) to initial values (shared), or back. Secrets stay out of the
            // shared file, so persist skips them.
            var env = row as EnvVarViewModel;
            var values = new MenuItem { Header = "Current values" };
            if (env is not null)
            {
                values.Items.Add(Item("Persist this one (current → initial)", () => env.Value = env.Current, enabled: !env.Secret && env.Current.Length > 0));
                values.Items.Add(Item("Reset this one (clear current)", () => env.Current = "", enabled: env.Current.Length > 0));
                values.Items.Add(new Separator());
            }
            values.Items.Add(Item("Persist all (current → initial)", () =>
            {
                foreach (var v in Rows.OfType<EnvVarViewModel>().Where(v => !v.Secret && v.Current.Length > 0)) v.Value = v.Current;
            }));
            values.Items.Add(Item("Reset all (clear current values)", () =>
            {
                foreach (var v in Rows.OfType<EnvVarViewModel>()) v.Current = "";
            }));
            menu.Items.Add(values);
        }
        if (box is not null)
        {
            menu.Items.Add(new Separator());
            if (VariableMenu.SetValue(box, VariableHighlight.TokenOf(box)) is { } set) menu.Items.Add(set);
            if (VariableMenu.Extract(box, box.SelectedText, VariableMenu.ReplaceLater(box)) is { } extract) menu.Items.Add(extract);
            menu.Items.Add(VariableMenu.Build(box, v => VariableMenu.InsertInto(box, v)));
        }
    }

    /// <summary>A to Z by name (stable: rows of the same name keep their order); empty names last.</summary>
    void SortByName()
    {
        if (_rows is null) return;
        var sorted = Rows.OrderBy(r => r.Key.Length == 0).ThenBy(r => r.Key, StringComparer.OrdinalIgnoreCase).ToList();
        if (sorted.SequenceEqual(Rows)) return;
        _rows.Clear();
        foreach (var r in sorted) _rows.Add(r);
    }

    static string Format(IEnumerable<IKeyValueRow> rows) =>
        KeyValueText.Format(rows.Select(r => new KeyValue { Key = r.Key, Value = r.Value, Enabled = r.Enabled }));

    string AsJson()
    {
        var obj = new JsonObject();
        foreach (var r in Rows.Where(r => r.Enabled && r.Key.Length > 0)) obj[r.Key] = r.Value;
        return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    IKeyValueRow Duplicate(IKeyValueRow row)
    {
        var copy = NewRow(row.Key, row.Value, row.Enabled);
        switch (row, copy)
        {
            case (KeyValueViewModel a, KeyValueViewModel b): (b.Description, b.IsFile, b.ContentType) = (a.Description, a.IsFile, a.ContentType); break;
            case (EnvVarViewModel a, EnvVarViewModel b): (b.Current, b.Secret) = (a.Current, a.Secret); break;
        }
        return copy;
    }

    /// <summary>
    /// Clipboard rows: a JSON object / array of {key, value}, a .env file, or key: value lines. Inserted after <paramref name="after"/>;
    /// in a variable editor (environment, globals, collection variables) a name it already has gets the new value instead.
    /// </summary>
    async Task PasteRowsAsync(IKeyValueRow? after)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard || await clipboard.TryGetTextAsync() is not { Length: > 0 } text || _rows is null) return;
        var variables = IsEnvironment || VariableMenu.FindTab(this) is EnvironmentsTabViewModel or FolderTabViewModel;
        var at = after is null ? _rows.Count : _rows.IndexOf(after) + 1;
        foreach (var kv in ParseRows(text))
            if (variables && kv.Key.Length > 0 && Rows.FirstOrDefault(r => r.Key == kv.Key) is { } row) (row.Value, row.Enabled) = (kv.Value, kv.Enabled);
            else _rows.Insert(at++, NewRow(kv.Key, kv.Value, kv.Enabled));
    }

    internal static List<KeyValue> ParseRows(string text)
    {
        try
        {
            switch (JsonNode.Parse(text))
            {
                case JsonObject o:
                    return [.. o.Select(p => new KeyValue { Key = p.Key, Value = p.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : p.Value?.ToJsonString() ?? "" })];
                case JsonArray a:
                    return [.. a.OfType<JsonObject>().Select(o => new KeyValue
                    {
                        Key = (string?)(o["key"] ?? o["name"]) ?? "",
                        Value = (string?)o["value"] ?? "",
                        Enabled = o["enabled"] is not JsonValue e || !e.TryGetValue<bool>(out var b) || b,
                    })];
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
        return KeyValueText.ParseDotEnv(text) ?? KeyValueText.Parse(text);
    }

    static void CopyText(string text) => _ = Ui.CopyTextAsync(text);

    /// <summary>
    /// The rows plus the trailing placeholder, as one observable list (WPF: CompositeCollection). Row indexes are unchanged,
    /// so the rows' change notifications pass through as they are.
    /// </summary>
    sealed class RowsWithPlaceholder(IList rows, object placeholder) : IList, INotifyCollectionChanged
    {
        readonly IList _rows = rows;
        readonly object _placeholder = placeholder;

        public event NotifyCollectionChangedEventHandler? CollectionChanged;

        void Forward(object? sender, NotifyCollectionChangedEventArgs e) => CollectionChanged?.Invoke(this, e);

        /// <summary>Forwards the rows' changes while on; turned on again, a reset covers whatever changed while off.</summary>
        public void Watch(bool on)
        {
            if (_rows is not INotifyCollectionChanged incc) return;
            if (!on)
            {
                incc.CollectionChanged -= Forward;
                return;
            }
            incc.CollectionChanged += Forward;
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        public int Count => _rows.Count + 1;
        public object? this[int index]
        {
            get => index == _rows.Count ? _placeholder : _rows[index];
            set => throw new NotSupportedException();
        }
        public bool IsReadOnly => true;
        public bool IsFixedSize => false;
        public bool IsSynchronized => false;
        public object SyncRoot => this;
        public int IndexOf(object? value) => ReferenceEquals(value, _placeholder) ? _rows.Count : _rows.IndexOf(value);
        public bool Contains(object? value) => IndexOf(value) >= 0;
        public IEnumerator GetEnumerator()
        {
            foreach (var r in _rows) yield return r;
            yield return _placeholder;
        }
        public void CopyTo(Array array, int index)
        {
            foreach (var item in this) array.SetValue(item, index++);
        }
        public int Add(object? value) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public void Insert(int index, object? value) => throw new NotSupportedException();
        public void Remove(object? value) => throw new NotSupportedException();
        public void RemoveAt(int index) => throw new NotSupportedException();
    }
}

/// <summary>The placeholder ("Add key") row of a <see cref="KeyValueGrid"/>; its own type so a DataTemplate can match it.</summary>
public class KeyValueNewRow;

/// <summary>The placeholder row under environment variables.</summary>
public sealed class EnvVarNewRow : KeyValueNewRow;
