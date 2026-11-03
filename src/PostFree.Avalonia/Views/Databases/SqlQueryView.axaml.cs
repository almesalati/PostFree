using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using PostFree.Core.Sql;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The SQL query tab. Keeps the view-model's caret and selection current (Run uses them) and puts the caret on an error's position.
/// </summary>
public partial class SqlQueryView : UserControl
{
    SqlQueryTabViewModel? _vm;

    public SqlQueryView()
    {
        InitializeComponent();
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
    }

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SqlQueryTabViewModel.ErrorAt) && _vm?.ErrorAt is { } at && at <= Editor.Document.TextLength)
        {
            Editor.CaretOffset = at;
            Editor.TextArea.Caret.BringCaretToView();
        }
    }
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
