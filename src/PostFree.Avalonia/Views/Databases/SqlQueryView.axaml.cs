using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using PostFree.Core.Sql;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The SQL query tab. Keeps the view-model's caret and selection current (Run uses them), puts the caret on an error's position and
/// underlines it (<see cref="SqlEditorMarks"/>).
/// </summary>
public partial class SqlQueryView : UserControl
{
    SqlQueryTabViewModel? _vm;
    readonly SqlEditorMarks _marks;

    public SqlQueryView()
    {
        InitializeComponent();
        _marks = new SqlEditorMarks(Editor);
        _marks.ErrorCleared += () => _vm?.ClearError();
        Editor.TextArea.Caret.PositionChanged += (_, _) => Track();
        Editor.TextArea.SelectionChanged += (_, _) => Track();
    }

    void Track()
    {
        if (_vm is null) return;
        _vm.Caret = Editor.CaretOffset;
        _vm.SelectionStart = Editor.SelectionStart;
        _vm.SelectionLength = Editor.SelectionLength;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = DataContext as SqlQueryTabViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmChanged;
        ShowError();
    }

    void ShowError() => _marks.SetError(_vm?.ErrorAt, _vm?.ErrorLength ?? 0, _vm?.ErrorText);

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SqlQueryTabViewModel.ErrorAt)) return;
        ShowError();
        if (_vm?.ErrorAt is { } at && at <= Editor.Document.TextLength)
        {
            Editor.CaretOffset = at;
            Editor.TextArea.Caret.BringCaretToView();
        }
    }

    /// <summary>Lists the saved queries as the Open menu opens (they change as files are saved, synced or renamed).</summary>
    void SavedMenu_Opening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout menu || _vm is not { } vm) return;
        var queries = vm.SavedQueries();
        List<object> items = queries.Count == 0
            ? [new MenuItem { Header = "No saved queries yet: save this one with Ctrl+S", IsEnabled = false }]
            : [.. queries.Select(q => new MenuItem
            {
                Header = q.Group is { Name.Length: > 0 } g ? $"{g.Name} / {q.Name}" : q.Name,
                Command = vm.OpenSavedCommand,
                CommandParameter = q,
            })];
        // The script library's SQL scripts (Scripts pane), by their folder path.
        var library = vm.Owner.Scripts;
        var scripts = library.Roots.SelectMany(Flatten).Where(n => n.IsSql).ToList();
        if (scripts.Count > 0)
        {
            items.Add(new Separator());
            items.Add(new MenuItem { Header = "Script library (scripts/)", IsEnabled = false });
            items.AddRange(scripts.Select(n => new MenuItem { Header = n.Path, Command = library.OpenCommand, CommandParameter = n }));
        }
        menu.ItemsSource = items;

        static IEnumerable<ScriptNode> Flatten(ScriptNode n) => n.Children.SelectMany(Flatten).Prepend(n);
    }

    /// <summary>Inserts a prompt snippet (the menu item's Tag) at the caret, its label selected to type over.</summary>
    void InsertPrompt_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.Tag is not string snippet) return;
        var at = Editor.CaretOffset;
        Editor.Document.Insert(at, snippet);
        var label = snippet.IndexOf('"', StringComparison.Ordinal) + 1;
        Editor.Select(at + label, snippet.IndexOf('"', label) - label);
        Editor.Focus();
    }

    void PlanReset_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => PlanDiagram.ResetLayout();
    void PlanZoomIn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => PlanDiagram.ZoomBy(1.15);
    void PlanZoomOut_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => PlanDiagram.ZoomBy(1 / 1.15);
    void PlanFit_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => PlanDiagram.Fit();
}

/// <summary>Small converters of the SQL views.</summary>
public static class SqlConverters
{
    /// <summary>"12:04 · 3 ms · 20 rows · orders" (or the error) under a history entry.</summary>
    public static IValueConverter HistoryLine { get; } = new FuncValueConverter<SqlHistoryEntry?, string>(e => e is null ? "" :
        $"{e.At.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)} · {ExplainPlan.Ms(e.Ms)}{(e.Error is { } err ? " · " + err : $" · {e.Rows.ToString("N0", CultureInfo.CurrentCulture)} rows")}");

    public static IValueConverter YesNo { get; } = new FuncValueConverter<bool, string>(b => b ? "yes" : "no");

    public static IValueConverter Granted { get; } = new FuncValueConverter<bool, string>(b => b ? "granted" : "waiting");

    public static IValueConverter MoreThanOne { get; } = new FuncValueConverter<int, bool>(n => n > 1);

    /// <summary>A plan node's heat (0–1) as the width of its bar.</summary>
    public static IValueConverter HeatWidth { get; } = new FuncValueConverter<double, double>(h => Math.Max(0, h) * 320);
}
