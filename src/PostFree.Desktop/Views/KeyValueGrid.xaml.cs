using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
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
    public static readonly DependencyProperty ShowFileColumnProperty = DependencyProperty.Register(
        nameof(ShowFileColumn), typeof(bool), typeof(KeyValueGrid), new PropertyMetadata(false));

    public static readonly DependencyProperty HeaderNamesProperty = DependencyProperty.Register(
        nameof(HeaderNames), typeof(IEnumerable), typeof(KeyValueGrid), new PropertyMetadata(null));

    /// <summary>The placeholder row at the end of the list.</summary>
    internal static readonly object NewRowItem = new();

    public static IValueConverter IsPositive { get; } = new PositiveConverter();

    const string DragFormat = "PostFree.KeyValueRow";

    IList? _rows;
    Type _rowType = typeof(KeyValueViewModel);
    readonly DispatcherTimer _bulkApply;
    bool _loadingBulk;

    public KeyValueGrid()
    {
        InitializeComponent();
        _bulkApply = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => ApplyBulk(), Dispatcher);
        _bulkApply.Stop();
        DataContextChanged += (_, _) => Bind();
        AddHandler(ContextMenuOpeningEvent, new ContextMenuEventHandler(OnContextMenuOpening));
    }

    public bool ShowFileColumn
    {
        get => (bool)GetValue(ShowFileColumnProperty);
        set => SetValue(ShowFileColumnProperty, value);
    }

    public IEnumerable? HeaderNames
    {
        get => (IEnumerable?)GetValue(HeaderNamesProperty);
        set => SetValue(HeaderNamesProperty, value);
    }

    bool IsEnvironment => _rowType == typeof(EnvVarViewModel);
    public string KeyLabel => IsEnvironment ? "Add variable" : "Add key";
    public string ValueLabel => IsEnvironment ? "Initial value" : "Value";
    public string ExtraLabel => IsEnvironment ? "Current value" : "Description";

    IEnumerable<IKeyValueRow> Rows => _rows?.Cast<IKeyValueRow>() ?? [];

    void Bind()
    {
        if (BulkToggle.IsChecked == true) BulkToggle.IsChecked = false; // applies to the old list
        _rows = DataContext as IList;
        _rowType = _rows?.GetType().GetGenericArguments().FirstOrDefault() ?? typeof(KeyValueViewModel);
        KeyHeader.Text = IsEnvironment ? "Variable" : "Key";
        ValueHeader.Text = ValueLabel;
        ExtraHeader.Text = ExtraLabel;
        List.ItemsSource = _rows is null ? null : new CompositeCollection { new CollectionContainer { Collection = _rows }, NewRowItem };
    }

    IKeyValueRow NewRow(string key = "", string value = "", bool enabled = true)
    {
        var row = (IKeyValueRow)Activator.CreateInstance(_rowType)!;
        (row.Key, row.Value, row.Enabled) = (key, value, enabled);
        return row;
    }

    // ---- Typing into the placeholder row ----

    void NewCell_TextChanged(object sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender;
        if (box.Text.Length == 0 || _rows is null) return;
        var row = NewRow();
        switch (box.Name)
        {
            case "KeyBox": row.Key = box.Text; break;
            case "ValueBox": row.Value = box.Text; break;
            default: SetExtra(row, box.Text); break;
        }
        var field = box.Name;
        box.Text = "";
        _rows.Add(row);
        FocusCell(row, field);
    }

    static void SetExtra(IKeyValueRow row, string text)
    {
        if (row is EnvVarViewModel env) env.Current = text;
        else if (row is KeyValueViewModel kv) kv.Description = text;
    }

    void FocusCell(object row, string field) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        if (List.ItemContainerGenerator.ContainerFromItem(row) is not ContentPresenter presenter) return;
        presenter.ApplyTemplate();
        // Rows get their template from the list's selector; ContentTemplate stays null then.
        var template = presenter.ContentTemplate ?? presenter.ContentTemplateSelector?.SelectTemplate(row, presenter);
        if (template?.FindName(field, presenter) is not TextBox box) return;
        box.Focus();
        box.CaretIndex = box.Text.Length;
    });

    // ---- Row buttons ----

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is IKeyValueRow row) _rows?.Remove(row);
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not KeyValueViewModel row) return;
        var dlg = new OpenFileDialog { Title = "Choose file" };
        if (dlg.ShowDialog() == true) row.Value = dlg.FileName;
    }

    // ---- Drag to reorder ----

    Point _dragStart;
    IKeyValueRow? _dragRow;

    void Grip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);
        _dragRow = ((FrameworkElement)sender).DataContext as IKeyValueRow;
        e.Handled = true;
    }

    void Grip_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragRow is not { } row || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(this) - _dragStart;
        if (Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragRow = null;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(DragFormat, row), DragDropEffects.Move);
    }

    void Row_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    void Row_Drop(object sender, DragEventArgs e)
    {
        if (_rows is null || e.Data.GetData(DragFormat) is not IKeyValueRow dragged || !_rows.Contains(dragged)) return;
        var target = ((FrameworkElement)sender).DataContext;
        if (ReferenceEquals(target, dragged)) return;
        var to = target is IKeyValueRow t ? _rows.IndexOf(t) : _rows.Count - 1;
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
            _bulkEditor = new CodeEditor { ShowLineNumbers = false, Visibility = Visibility.Collapsed };
            Grid.SetRow(_bulkEditor, 1);
            _bulkEditor.TextChanged += BulkEditor_TextChanged;
            ((Grid)Content).Children.Add(_bulkEditor);
            return _bulkEditor;
        }
    }

    void Bulk_Checked(object sender, RoutedEventArgs e)
    {
        _loadingBulk = true;
        BulkEditor.Text = KeyValueText.Format(Rows.Select(r => new KeyValue { Key = r.Key, Value = r.Value, Enabled = r.Enabled }));
        _loadingBulk = false;
        (List.Visibility, BulkEditor.Visibility) = (Visibility.Collapsed, Visibility.Visible);
        (KeyHeader.Visibility, ValueHeader.Visibility, ExtraHeader.Visibility, BulkHint.Visibility) =
            (Visibility.Collapsed, Visibility.Collapsed, Visibility.Collapsed, Visibility.Visible);
        BulkToggle.Content = "Key-value edit";
        BulkEditor.Focus();
    }

    void Bulk_Unchecked(object sender, RoutedEventArgs e)
    {
        ApplyBulk();
        (List.Visibility, BulkEditor.Visibility) = (Visibility.Visible, Visibility.Collapsed);
        (KeyHeader.Visibility, ValueHeader.Visibility, ExtraHeader.Visibility, BulkHint.Visibility) =
            (Visibility.Visible, Visibility.Visible, Visibility.Visible, Visibility.Collapsed);
        BulkToggle.Content = "Bulk edit";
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
        if (_rows is null || _bulkEditor is null || BulkToggle.IsChecked != true && _bulkEditor.Visibility != Visibility.Visible) return;
        var pool = Rows.ToList();
        List<IKeyValueRow> next = [];
        foreach (var p in KeyValueText.Parse(BulkEditor.Text))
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

    void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        FrameworkElement? owner = null;
        for (var d = source; d is not null && d != this; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
            if (d is FrameworkElement { ContextMenu: not null } fe) { owner = fe; break; }
        if (owner?.ContextMenu is not { } menu || _bulkEditor is not null && (_bulkEditor.IsAncestorOf(owner) || owner == _bulkEditor)) return;
        var box = owner as TextBox;
        var row = owner.DataContext as IKeyValueRow;
        menu.Items.Clear();
        Fill(menu, box, row);
    }

    /// <summary>Builds the row / cell menu (public for the visual check harness).</summary>
    public void Fill(ItemsControl menu, TextBox? box, IKeyValueRow? row)
    {
        MenuItem Item(string header, Action action, string? gesture = null, bool enabled = true)
        {
            var item = new MenuItem { Header = header, InputGestureText = gesture, IsEnabled = enabled };
            item.Click += (_, _) => action();
            return item;
        }

        if (box is not null)
        {
            menu.Items.Add(new MenuItem { Header = "Cut", Command = ApplicationCommands.Cut, CommandTarget = box });
            menu.Items.Add(new MenuItem { Header = "Copy", Command = ApplicationCommands.Copy, CommandTarget = box });
            menu.Items.Add(new MenuItem { Header = "Paste", Command = ApplicationCommands.Paste, CommandTarget = box });
            menu.Items.Add(new Separator());
        }

        var copy = new MenuItem { Header = "Copy rows" };
        if (row is not null) copy.Items.Add(Item("Row", () => CopyText(Format([row]).TrimEnd())));
        copy.Items.Add(Item("All as JSON", () => CopyText(AsJson())));
        copy.Items.Add(Item("All as key: value", () => CopyText(Format(Rows))));
        menu.Items.Add(copy);
        menu.Items.Add(Item("Paste rows", () => PasteRows(row), enabled: Clipboard.ContainsText()));
        if (row is not null)
        {
            menu.Items.Add(Item("Duplicate row", () => _rows?.Insert(_rows.IndexOf(row) + 1, Duplicate(row))));
            menu.Items.Add(Item(row.Enabled ? "Disable row" : "Enable row", () => row.Enabled = !row.Enabled));
            menu.Items.Add(Item("Delete row", () => _rows?.Remove(row)));
        }
        if (box is not null)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(VariableMenu.Build(box, v => VariableMenu.InsertInto(box, v)));
        }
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
            case (KeyValueViewModel a, KeyValueViewModel b): (b.Description, b.IsFile) = (a.Description, a.IsFile); break;
            case (EnvVarViewModel a, EnvVarViewModel b): (b.Current, b.Secret) = (a.Current, a.Secret); break;
        }
        return copy;
    }

    /// <summary>Clipboard rows: a JSON object / array of {key, value}, or key: value lines. Inserted after <paramref name="after"/>.</summary>
    void PasteRows(IKeyValueRow? after)
    {
        if (_rows is null || !Clipboard.ContainsText()) return;
        var at = after is null ? _rows.Count : _rows.IndexOf(after) + 1;
        foreach (var kv in ParseRows(Clipboard.GetText())) _rows.Insert(at++, NewRow(kv.Key, kv.Value, kv.Enabled));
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
        return KeyValueText.Parse(text);
    }

    static void CopyText(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    sealed class PositiveConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is int n && n > 0;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

/// <summary>Picks the row template: environment variable, request key/value, or the trailing placeholder row.</summary>
public sealed class KeyValueRowSelector : DataTemplateSelector
{
    public DataTemplate? Kv { get; set; }
    public DataTemplate? Env { get; set; }
    public DataTemplate? New { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item switch
    {
        EnvVarViewModel => Env,
        IKeyValueRow => Kv,
        _ => New,
    };
}
