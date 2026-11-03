using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Core.Erd;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public static class ErdConverters
{
    public static readonly IValueConverter ScriptButton = new FuncValueConverter<bool, string>(modelFirst => modelFirst ? "Generate DDL" : "Review SQL");
    public static readonly IValueConverter ScriptTitle = new FuncValueConverter<bool, string>(modelFirst => modelFirst ? "CREATE script" : "Changes → SQL");

    /// <summary>A foreign key action as SQL writes it ("SET NULL").</summary>
    public static readonly Avalonia.Controls.Templates.IDataTemplate ActionTemplate =
        new Avalonia.Controls.Templates.FuncDataTemplate<ErdFkAction>((a, _) => new TextBlock { Text = ErdCanvas.Action(a) });
}

/// <summary>
/// A diagram tab's view. The canvas draws and edits; this hosts the toolbar actions that need the canvas (fit, zoom, exports),
/// the in-place text box for notes and area titles, the find box and the colour menu.
/// </summary>
public partial class ErdView : UserControl
{
    object? _editing;

    public ErdView()
    {
        InitializeComponent();
        Canvas.EditTextRequested += BeginEdit;
        InlineEditor.LostFocus += (_, _) => EndEdit(commit: true);
        InlineEditor.AddHandler(KeyDownEvent, InlineEditor_KeyDown, RoutingStrategies.Tunnel);
        Find.SelectionChanged += (_, _) =>
        {
            if (Find.SelectedItem is string key)
            {
                Vm?.Reveal(key);
                Canvas.Focus();
            }
        };
        Find.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Vm is not { } vm) return;
            var text = Find.Text?.Trim() ?? "";
            var key = vm.TableKeys.FirstOrDefault(k => string.Equals(k, text, StringComparison.OrdinalIgnoreCase))
                ?? vm.TableKeys.FirstOrDefault(k => k.Contains(text, StringComparison.OrdinalIgnoreCase));
            if (key is null) return;
            vm.Reveal(key);
            Canvas.Focus();
            e.Handled = true;
        };
        FillColors();
        AttachedToVisualTree += (_, _) => Canvas.Focus();
    }

    ErdTabViewModel? Vm => DataContext as ErdTabViewModel;

    void FillColors()
    {
        var none = new MenuItem { Header = "Default" };
        none.Click += (_, _) => Vm?.SetColor(null);
        ((MenuFlyout)ColorButton.Flyout!).Items.Add(none);
        for (var i = 0; i < ErdPalette.Names.Length; i++)
        {
            var name = ErdPalette.Names[i];
            var swatch = new Rectangle { Width = 14, Height = 14, RadiusX = 3, RadiusY = 3 };
            swatch.Bind(Shape.FillProperty, swatch.GetResourceObservable(ErdCanvas.PaletteBrushes[i]));
            var item = new MenuItem { Header = char.ToUpperInvariant(name[0]) + name[1..], Icon = swatch };
            item.Click += (_, _) => Vm?.SetColor(name);
            ((MenuFlyout)ColorButton.Flyout!).Items.Add(item);
        }
    }

    Point Center => new(Canvas.Bounds.Width / 2, Canvas.Bounds.Height / 2);

    (double X, double Y) CenterWorld => ((Center.X - Canvas.Pan.X) / Canvas.Zoom, (Center.Y - Canvas.Pan.Y) / Canvas.Zoom);

    void AddTable_Click(object? sender, RoutedEventArgs e)
    {
        var (x, y) = CenterWorld;
        Vm?.AddTable(x - 90, y - 40);
        Canvas.Focus();
    }

    void AddNote_Click(object? sender, RoutedEventArgs e)
    {
        var (x, y) = CenterWorld;
        if (Vm?.AddNote(x - 110, y - 60) is { } note) BeginEdit(note, new Rect(Center.X - 110 * Canvas.Zoom, Center.Y - 60 * Canvas.Zoom, Math.Max(160, 220 * Canvas.Zoom), Math.Max(80, 120 * Canvas.Zoom)));
    }

    void AddArea_Click(object? sender, RoutedEventArgs e)
    {
        var (x, y) = CenterWorld;
        Vm?.AddArea(x - 240, y - 160);
        Canvas.Focus();
    }

    void Fit_Click(object? sender, RoutedEventArgs e) => Canvas.Fit();
    void ZoomIn_Click(object? sender, RoutedEventArgs e) => Canvas.ZoomBy(ErdCanvas.ZoomStep);
    void ZoomOut_Click(object? sender, RoutedEventArgs e) => Canvas.ZoomBy(1 / ErdCanvas.ZoomStep);
    void Minimap_Click(object? sender, RoutedEventArgs e) => Canvas.ShowMinimap = (sender as MenuItem)?.IsChecked != false;

    void CloseScript_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.IsScriptOpen = false;
    }

    async void ExportPng_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { Scene: { } scene } vm || await Ui.PickSaveFileAsync("Export PNG", vm.Title + ".png", "PNG image|*.png") is not { } path) return;
        var (colors, diagram, font) = (Canvas.SvgColors(), vm.Diagram, Canvas.FontFamilyName);
        var t0 = Perf.Now;
        var bytes = await Task.Run(() => ErdPng.Write(scene, diagram, colors, font));
        Perf.Log("erd png render", t0);
        await vm.WriteExportAsync(path, bytes);
    }

    async void ExportSvg_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { Scene: { } scene } vm || await Ui.PickSaveFileAsync("Export SVG", vm.Title + ".svg", "SVG image|*.svg") is not { } path) return;
        var colors = Canvas.SvgColors();
        var diagram = vm.Diagram;
        var svg = await Task.Run(() => ErdSvg.Write(scene, diagram, colors));
        await vm.WriteExportAsync(path, System.Text.Encoding.UTF8.GetBytes(svg));
    }

    // ---- In-place text: a note's text, an area's title ----

    void BeginEdit(object item, Rect at)
    {
        EndEdit(commit: true);
        _editing = item;
        InlineEditor.AcceptsReturn = item is ErdNote;
        InlineEditor.Text = item is ErdNote n ? n.Text : ((ErdArea)item).Title;
        InlineEditor.Width = at.Width;
        InlineEditor.Height = item is ErdNote ? at.Height : double.NaN;
        Avalonia.Controls.Canvas.SetLeft(InlineEditor, at.X);
        Avalonia.Controls.Canvas.SetTop(InlineEditor, at.Y);
        InlineEditor.IsVisible = true;
        InlineEditor.Focus();
        InlineEditor.SelectAll();
    }

    void EndEdit(bool commit)
    {
        if (_editing is not { } item) return;
        _editing = null;
        InlineEditor.IsVisible = false;
        var text = InlineEditor.Text ?? "";
        if (commit && Vm is { } vm)
        {
            if (item is ErdNote note) vm.SetNoteText(note.Id, text.ReplaceLineEndings("\n"));
            else if (item is ErdArea area && text.Trim().Length > 0) vm.SetAreaTitle(area.Id, text.Trim());
        }
        Canvas.Focus();
    }

    void InlineEditor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) EndEdit(commit: false);
        else if (e.Key == Key.Enter && (_editing is ErdArea || (e.KeyModifiers & KeyModifiers.Control) != 0)) EndEdit(commit: true);
        else return;
        e.Handled = true;
    }
}
