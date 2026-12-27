using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using FluentIcons.Common;
using PostFree.Core.Sql;
using PostFree.Desktop.Shortcuts;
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
        Editor.OwnMenu = AddMenu;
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
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmChanged;
            _vm.EditRequested -= Edit;
            _vm.GoToRequested -= GoTo;
        }
        _vm = DataContext as SqlQueryTabViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmChanged;
            _vm.EditRequested += Edit;
            _vm.GoToRequested += GoTo;
        }
        ShowError();
    }

    void ShowError() => _marks.SetError(_vm?.ErrorAt, _vm?.ErrorLength ?? 0, _vm?.ErrorText);

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SqlQueryTabViewModel.ErrorAt)) return;
        ShowError();
        if (_vm?.ErrorAt is { } at) GoTo(at);
    }

    void GoTo(int offset)
    {
        if (offset > Editor.Document.TextLength) return;
        Editor.CaretOffset = offset;
        Editor.TextArea.Caret.BringCaretToView();
    }

    /// <summary>One undo step: the editor's undo brings back what a format or a history entry replaced.</summary>
    void Edit(int start, int length, string text)
    {
        if (start + length > Editor.Document.TextLength) return;
        var caret = Editor.CaretOffset;
        Editor.Document.Replace(start, length, text);
        Editor.CaretOffset = length == 0 ? start + text.Length : Math.Min(caret, Editor.Document.TextLength);
        Editor.Focus();
    }

    void AddMenu(ItemsControl menu)
    {
        if (_vm is not { } vm) return;
        void Add(string header, System.Windows.Input.ICommand command, Shortcut keys, Symbol icon, object? parameter = null, bool enabled = true) =>
            menu.Items.Add(new MenuItem { Header = header, Command = command, CommandParameter = parameter, IsEnabled = enabled, InputGesture = ShortcutKeys.Gesture(keys), Icon = CodeEditor.MenuIcon(icon) });
        var ready = !vm.IsRunning && vm.Connection is not null && !string.IsNullOrWhiteSpace(vm.Sql);
        Add(Editor.SelectionLength > 0 ? "Run selection" : "Run statement", vm.RunCommand, AppShortcuts.SqlRun, Symbol.Play, enabled: ready);
        Add("Run all", vm.RunAllCommand, AppShortcuts.SqlRunAll, Symbol.TextBulletList, enabled: ready);
        Add("Explain", vm.ExplainCommand, AppShortcuts.SqlExplain, Symbol.Flow, false, ready);
        Add("Explain analyze (runs it)", vm.ExplainCommand, AppShortcuts.SqlExplainAnalyze, Symbol.Flow, true, ready);
        menu.Items.Add(new Separator());
        Add("Format SQL", vm.FormatCommand, AppShortcuts.SqlFormat, Symbol.TextAlignLeft);
        Add("Comment or uncomment", new CommunityToolkit.Mvvm.Input.RelayCommand(ToggleComment), AppShortcuts.SqlComment, Symbol.Comment);
        Add("Save", vm.SaveQueryCommand, AppShortcuts.Save, Symbol.Save);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && ShortcutKeys.Gesture(AppShortcuts.SqlComment)?.Matches(e) == true)
        {
            ToggleComment();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    /// <summary>Puts <c>-- </c> before the selected lines, or takes it away when every one of them has it; one undo step.</summary>
    internal void ToggleComment()
    {
        var doc = Editor.Document;
        var (first, last) = (doc.GetLineByOffset(Editor.SelectionStart).LineNumber, doc.GetLineByOffset(Editor.SelectionStart + Editor.SelectionLength).LineNumber);
        if (last > first && doc.GetLineByNumber(last).Offset == Editor.SelectionStart + Editor.SelectionLength) last--; // the selection ends before that line
        var lines = Enumerable.Range(first, last - first + 1).Select(doc.GetLineByNumber).Select(l => (Line: l, Text: doc.GetText(l))).Where(l => l.Text.AsSpan().Trim().Length > 0).ToList();
        if (lines.Count == 0) return;
        var remove = lines.All(l => l.Text.AsSpan().TrimStart().StartsWith("--"));
        using (doc.RunUpdate())
            foreach (var (line, text) in lines)
            {
                var indent = text.Length - text.AsSpan().TrimStart().Length;
                if (remove) doc.Remove(line.Offset + indent, text.AsSpan(indent).StartsWith("-- ") ? 3 : 2);
                else doc.Insert(line.Offset + indent, "-- ");
            }
    }

    // ---- History and messages: menus of their rows ----

    MenuItem Entry(string header, System.Windows.Input.ICommand command, object? row, Symbol icon) =>
        new() { Header = header, Command = command, CommandParameter = row, Icon = CodeEditor.MenuIcon(icon) };

    void History_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is not { } vm || (e.Source as StyledElement)?.DataContext is not SqlHistoryEntry entry) return;
        new ContextMenu
        {
            ItemsSource = new Control[]
            {
                Entry("Replace the editor's text", vm.UseHistoryCommand, entry, Symbol.ArrowUndo), Entry("Insert at the caret", vm.InsertHistoryCommand, entry, Symbol.TextAdd),
                Entry("Open in a new tab", vm.OpenHistoryCommand, entry, Symbol.TabAdd), new Separator(), Entry("Copy SQL", vm.CopyHistoryCommand, entry, Symbol.Copy),
            },
        }.Open(sender as Control);
        e.Handled = true;
    }

    void Messages_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is not { } vm || (e.Source as StyledElement)?.DataContext is not SqlMessageRow row) return;
        var menu = new ContextMenu();
        if (row.Index is not null)
        {
            menu.Items.Add(Entry(row.IsError ? "Go to the error" : "Go to the statement", vm.GoToMessageCommand, row, Symbol.ArrowRight));
            menu.Items.Add(Entry("Run this statement alone", vm.RunAloneCommand, row, Symbol.Play));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(Entry("Copy message", vm.CopyMessageCommand, row, Symbol.Copy));
        if (row.Index is not null) menu.Items.Add(Entry("Copy statement", vm.CopyMessageStatementCommand, row, Symbol.Code));
        menu.Items.Add(Entry("Copy all messages", vm.CopyMessagesCommand, null, Symbol.CopySelect));
        menu.Open(sender as Control);
        e.Handled = true;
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
