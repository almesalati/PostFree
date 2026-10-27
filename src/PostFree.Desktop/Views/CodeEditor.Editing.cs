using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Editing extras for every <see cref="CodeEditor"/>: a context menu (clipboard, Beautify / Minify, Find, Replace, word wrap,
/// Insert variable ▸), Ctrl+H replace, and auto-closing brackets/quotes in JSON and JavaScript editors.
/// A view that sets its own ContextMenu keeps it.
/// </summary>
public sealed partial class CodeEditor
{
    ContextMenu? _menu;
    Popup? _replace;
    Wpf.Ui.Controls.TextBox? _findBox, _replaceBox;

    static readonly Dictionary<char, char> Pairs = new() { ['{'] = '}', ['['] = ']', ['('] = ')', ['"'] = '"' };

    void InitEditing()
    {
        // UI font, not the editor's monospace one it would inherit.
        ContextMenu = _menu = new ContextMenu { FontFamily = SystemFonts.MessageFontFamily };
        ContextMenuOpening += (_, _) => { if (ContextMenu == _menu) BuildMenu(_menu); };
        InputBindings.Add(new KeyBinding(new RelayCommand(ShowReplace), Key.H, ModifierKeys.Control));
        TextArea.TextEntering += OnTextEntering;
        TextArea.TextEntered += OnTextEntered;
    }

    bool AutoPairs => !IsReadOnly && Syntax is "Json" or "JavaScript";
    bool LooksLikeJson => Syntax == "Json" || Document.TextLength > 0 && Document.GetCharAt(0) is '{' or '[';

    // ---- Menu ----

    /// <summary>Rebuilt on each open (public for the visual check harness).</summary>
    public void BuildMenu(ItemsControl menu)
    {
        menu.Items.Clear();
        var editable = !IsReadOnly;
        MenuItem Command(string header, ICommand command, string gesture, bool enabled = true) =>
            new() { Header = header, Command = command, CommandTarget = TextArea, InputGestureText = gesture, IsEnabled = enabled };
        MenuItem Action(string header, Action action, string? gesture = null, bool enabled = true)
        {
            var item = new MenuItem { Header = header, InputGestureText = gesture, IsEnabled = enabled };
            item.Click += (_, _) => action();
            return item;
        }

        menu.Items.Add(Command("Cut", ApplicationCommands.Cut, "Ctrl+X", editable));
        menu.Items.Add(Command("Copy", ApplicationCommands.Copy, "Ctrl+C"));
        menu.Items.Add(Command("Paste", ApplicationCommands.Paste, "Ctrl+V", editable));
        menu.Items.Add(Command("Select all", ApplicationCommands.SelectAll, "Ctrl+A"));
        if (editable && LooksLikeJson)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Action("Beautify", () => Reformat(RequestTabViewModel.PrettyJson), "Ctrl+Alt+F"));
            menu.Items.Add(Action("Minify", () => Reformat(RequestTabViewModel.MinifyJson)));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Action("Find", () => ApplicationCommands.Find.Execute(null, TextArea), "Ctrl+F"));
        menu.Items.Add(Action("Replace", ShowReplace, "Ctrl+H", editable));
        var wrap = Action("Word wrap", () => WordWrap = !WordWrap);
        (wrap.IsCheckable, wrap.IsChecked) = (true, WordWrap);
        menu.Items.Add(wrap);
        if (editable)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(VariableMenu.Build(this, Insert));
        }
    }

    void Reformat(Func<string, string?> format)
    {
        if (format(Text) is not { } formatted || formatted == Text) return;
        Document.Replace(0, Document.TextLength, formatted);
    }

    void Insert(string text)
    {
        Document.Replace(SelectionStart, SelectionLength, text);
        Focus();
    }

    // ---- Auto-closing brackets and quotes ----

    void OnTextEntering(object? sender, TextCompositionEventArgs e)
    {
        if (!AutoPairs || e.Text.Length != 1 || SelectionLength > 0) return;
        var c = e.Text[0];
        var offset = CaretOffset;
        // Typing a closer just before the same closer steps over it.
        if (c is '}' or ']' or ')' or '"' && offset < Document.TextLength && Document.GetCharAt(offset) == c)
        {
            CaretOffset = offset + 1;
            e.Handled = true;
        }
    }

    void OnTextEntered(object? sender, TextCompositionEventArgs e)
    {
        if (!AutoPairs || e.Text.Length != 1 || !Pairs.TryGetValue(e.Text[0], out var close)) return;
        var offset = CaretOffset;
        var next = offset < Document.TextLength ? Document.GetCharAt(offset) : '\0';
        if (char.IsLetterOrDigit(next)) return;
        if (close == '"' && offset >= 2 && Document.GetCharAt(offset - 2) is var prev && (char.IsLetterOrDigit(prev) || prev == '\\')) return;
        Document.Insert(offset, close.ToString());
        CaretOffset = offset;
    }

    // ---- Replace (Ctrl+H) ----

    void ShowReplace()
    {
        if (IsReadOnly) return;
        if (_replace is null)
        {
            _findBox = new Wpf.Ui.Controls.TextBox { PlaceholderText = "Find", Width = 180, ClearButtonEnabled = false };
            _replaceBox = new Wpf.Ui.Controls.TextBox { PlaceholderText = "Replace", Width = 180, Margin = new Thickness(6, 0, 0, 0), ClearButtonEnabled = false };
            var next = new Wpf.Ui.Controls.Button { Content = "Replace", Margin = new Thickness(6, 0, 0, 0), ToolTip = "Replace and find next (Enter)" };
            var all = new Wpf.Ui.Controls.Button { Content = "All", Margin = new Thickness(6, 0, 0, 0), ToolTip = "Replace all" };
            next.Click += (_, _) => ReplaceNext();
            all.Click += (_, _) => ReplaceAll();
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Children = { _findBox, _replaceBox, next, all } };
            panel.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { ReplaceNext(); e.Handled = true; }
                else if (e.Key == Key.Escape) { _replace!.IsOpen = false; Focus(); e.Handled = true; }
            };
            var border = new Border { Child = panel, Padding = new Thickness(8), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
            border.SetResourceReference(Border.BackgroundProperty, "ApplicationBackgroundBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
            _replace = new Popup { Child = border, PlacementTarget = this, Placement = PlacementMode.Relative, StaysOpen = false, AllowsTransparency = true };
        }
        if (SelectionLength > 0 && !SelectedText.Contains('\n')) _findBox!.Text = SelectedText;
        _replace.HorizontalOffset = Math.Max(0, ActualWidth - 520);
        _replace.VerticalOffset = 4;
        _replace.IsOpen = true;
        Dispatcher.BeginInvoke(() => { _findBox!.Focus(); _findBox.SelectAll(); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    void ReplaceNext()
    {
        var find = _findBox?.Text ?? "";
        if (find.Length == 0) return;
        if (string.Equals(SelectedText, find, StringComparison.OrdinalIgnoreCase))
            Document.Replace(SelectionStart, SelectionLength, _replaceBox!.Text);
        var text = Text;
        var at = text.IndexOf(find, Math.Min(CaretOffset, text.Length), StringComparison.OrdinalIgnoreCase);
        if (at < 0) at = text.IndexOf(find, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return;
        Select(at, find.Length);
        ScrollTo(Document.GetLineByOffset(at).LineNumber, 0);
    }

    void ReplaceAll()
    {
        var find = _findBox?.Text ?? "";
        if (find.Length == 0) return;
        var text = Text;
        var replaced = Regex.Replace(text, Regex.Escape(find), _replaceBox!.Text.Replace("$", "$$", StringComparison.Ordinal), RegexOptions.IgnoreCase);
        if (replaced != text) Document.Replace(0, Document.TextLength, replaced); // one undo step
    }
}
