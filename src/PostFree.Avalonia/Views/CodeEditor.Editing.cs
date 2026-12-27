using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Editing extras for every <see cref="CodeEditor"/>: a context menu (clipboard, Beautify / Minify, Find, Replace, word wrap,
/// Insert variable ▸) and auto-closing brackets/quotes in JSON and JavaScript editors. A view that sets its own ContextMenu keeps it.
/// Replace is AvaloniaEdit's search panel in replace mode (the WPF app has its own popup: AvalonEdit's panel can't replace).
/// </summary>
public sealed partial class CodeEditor
{
    ContextMenu? _menu;

    static readonly Dictionary<char, char> Pairs = new() { ['{'] = '}', ['['] = ']', ['('] = ')', ['"'] = '"' };

    void InitEditing()
    {
        ContextMenu = _menu = new ContextMenu();
        // UI font, not the editor's monospace one it would inherit.
        Resource(_menu, FontFamilyProperty, "ContentControlThemeFontFamily");
        Resource(_menu, FontSizeProperty, "ControlContentThemeFontSize");
        _menu.Opening += (_, _) => { if (ContextMenu == _menu) BuildMenu(_menu); };
        TextArea.TextEntering += OnTextEntering;
        TextArea.TextEntered += OnTextEntered;
        TextArea.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (AvaloniaEdit.ApplicationCommands.Copy.Gesture?.Matches(e) == true && CopySelection()) e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// The selection as the document's source has it: a response document breaks long lines for display
    /// (<see cref="ResponseViewModel.DisplayLines(string)"/>) and those breaks must not end up inside a copied token.
    /// </summary>
    string SelectionText => SelectionWithoutDisplayBreaks ?? SelectedText;

    string? SelectionWithoutDisplayBreaks => SelectionLength == 0 || TextArea.Selection is AvaloniaEdit.Editing.RectangleSelection ? null
        : ResponseViewModel.TextWithoutDisplayBreaks(Document, SelectionStart, SelectionLength);

    /// <summary>Copies a selection that spans display breaks; false (AvaloniaEdit's own copy) for any other.</summary>
    bool CopySelection()
    {
        if (SelectionWithoutDisplayBreaks is not { } text || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return false;
        _ = clipboard.SetTextAsync(text);
        return true;
    }

    readonly VariableColorizer _variables;

    bool AutoPairs => _preferences.AutoClose && !IsReadOnly && Syntax is "Json" or "JavaScript";
    bool LooksLikeJson => Syntax == "Json" || Document.TextLength > 0 && Document.GetCharAt(0) is '{' or '[';

    // ---- Menu ----

    /// <summary>A view's own entries, added at the top of the menu each time it opens (run a query, save a response).</summary>
    public Action<ItemsControl>? OwnMenu { get; set; }

    /// <summary>Rebuilt on each open (public for the visual check harness).</summary>
    public void BuildMenu(ItemsControl menu)
    {
        menu.Items.Clear();
        var editable = !IsReadOnly;
        MenuItem Action(string header, Action action, KeyGesture? gesture = null, bool enabled = true, FluentIcons.Common.Symbol? icon = null)
        {
            var item = new MenuItem { Header = header, InputGesture = gesture, IsEnabled = enabled, Icon = MenuIcon(icon) };
            item.Click += (_, _) => action();
            return item;
        }

        OwnMenu?.Invoke(menu);
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        if (editable) menu.Items.Add(Action("Cut", Cut, AvaloniaEdit.ApplicationCommands.Cut.Gesture, CanCut, FluentIcons.Common.Symbol.Cut));
        menu.Items.Add(Action("Copy", () => { if (!CopySelection()) Copy(); }, AvaloniaEdit.ApplicationCommands.Copy.Gesture, CanCopy, FluentIcons.Common.Symbol.Copy));
        if (editable) menu.Items.Add(Action("Paste", Paste, AvaloniaEdit.ApplicationCommands.Paste.Gesture, icon: FluentIcons.Common.Symbol.ClipboardPaste));
        menu.Items.Add(Action("Select all", SelectAll, AvaloniaEdit.ApplicationCommands.SelectAll.Gesture));
        // The selection (or the whole text) in the Developer tools tab, on the tool that recognizes it.
        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel { HasWorkspace: true } main && Document.TextLength > 0)
        {
            var text = SelectionLength > 0 ? SelectionText
                : Document.TextLength <= 1024 * 1024 ? ResponseViewModel.TextWithoutDisplayBreaks(Document, 0, Document.TextLength) ?? Text : null;
            if (text is not null)
            {
                var tool = Core.Tools.ToolCatalog.Detect(text, 1) is [var t] ? t.Name : null;
                menu.Items.Add(Action(tool is null ? "Open in Developer tools" : $"Open in Developer tools: {tool}", () => main.OpenToolsWith(text)));
            }
        }
        if (editable && LooksLikeJson)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Action("Beautify", () => Reformat(RequestTabViewModel.PrettyJson), ShortcutKeys.Gesture(AppShortcuts.Beautify)));
            menu.Items.Add(Action("Minify", () => Reformat(RequestTabViewModel.MinifyJson)));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Action("Find", () => AvaloniaEdit.ApplicationCommands.Find.Execute(null, TextArea), AvaloniaEdit.ApplicationCommands.Find.Gesture, icon: FluentIcons.Common.Symbol.Search));
        if (editable) menu.Items.Add(Action("Replace", () => AvaloniaEdit.ApplicationCommands.Replace.Execute(null, TextArea),
            AvaloniaEdit.ApplicationCommands.Replace.Gesture));
        var wrap = Action("Word wrap", () => WordWrap = !WordWrap);
        (wrap.ToggleType, wrap.IsChecked) = (MenuItemToggleType.CheckBox, WordWrap);
        menu.Items.Add(wrap);
        var (start, length) = (SelectionStart, SelectionLength);
        var extract = length == 0 || length > 64 * 1024 ? null : VariableMenu.Extract(this, SelectionText, editable ? v =>
        {
            if (start + length <= Document.TextLength) Document.Replace(start, length, v);
        } : null);
        if (editable || extract is not null) menu.Items.Add(new Separator());
        if (VariableMenu.SetValue(this, _variables.Current) is { } set) menu.Items.Add(set);
        if (extract is not null) menu.Items.Add(extract);
        if (editable) menu.Items.Add(VariableMenu.Build(this, Insert));
    }

    internal static Control? MenuIcon(FluentIcons.Common.Symbol? icon) =>
        icon is { } i ? new FluentIcons.Avalonia.SymbolIcon { Symbol = i, Theme = AppThemes.Get("InlineIconTheme") } : null;

    /// <summary>Formats on the pool (multi-MB bodies take a while); skipped if the text changed meanwhile.</summary>
    async void Reformat(Func<string, string?> format)
    {
        var text = Text;
        var formatted = await Task.Run(() => format(text));
        if (formatted is null || formatted == text || Text != text) return;
        Document.Replace(0, Document.TextLength, formatted); // one undo step
    }

    void Insert(string text)
    {
        Document.Replace(SelectionStart, SelectionLength, text);
        TextArea.Focus();
    }

    // ---- Auto-closing brackets and quotes ----

    void OnTextEntering(object? sender, TextInputEventArgs e)
    {
        if (!AutoPairs || e.Text is not [var c] || SelectionLength > 0) return;
        var offset = CaretOffset;
        // Typing a closer just before the same closer steps over it.
        if (c is '}' or ']' or ')' or '"' && offset < Document.TextLength && Document.GetCharAt(offset) == c)
        {
            CaretOffset = offset + 1;
            e.Handled = true;
        }
    }

    void OnTextEntered(object? sender, TextInputEventArgs e)
    {
        if (!AutoPairs || e.Text is not [var c] || !Pairs.TryGetValue(c, out var close)) return;
        var offset = CaretOffset;
        var next = offset < Document.TextLength ? Document.GetCharAt(offset) : '\0';
        if (char.IsLetterOrDigit(next)) return;
        if (close == '"' && offset >= 2 && Document.GetCharAt(offset - 2) is var prev && (char.IsLetterOrDigit(prev) || prev == '\\')) return;
        Document.Insert(offset, close.ToString());
        CaretOffset = offset;
    }
}
