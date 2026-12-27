using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A variable visible to a tab, with the scope it resolves from (narrowest wins).</summary>
public sealed record VariableEntry(string Name, string? Value, string Scope);

/// <summary>Variables in scope for the tab hosting an element; "Insert variable ▸" menus.</summary>
public static class VariableMenu
{
    /// <summary>
    /// The tab view-model in <paramref name="element"/>'s DataContext chain: logical parents first (a context menu's is its
    /// owner), else visual ones.
    /// </summary>
    public static TabViewModel? FindTab(StyledElement? element)
    {
        for (var e = element; e is not null; e = e.Parent ?? (e as Visual)?.GetVisualParent())
        {
            if (e.DataContext is TabViewModel tab) return tab;
            if (e is TopLevel) break; // stop at the editor's window: walking on from a tool window never ended
        }
        return null;
    }

    /// <summary>The variable context a tab resolves with (globals + active environment for non-item tabs).</summary>
    /// <summary>
    /// Saved values (what a send uses), except inside an editor with pending edits: the Variables tab resolves against its
    /// edited globals and selected environment, a collection tab against its edited variables.
    /// </summary>
    public static VariableContext Context(TabViewModel tab)
    {
        if (tab is FolderTabViewModel { IsCollection: true } folder)
        {
            var c = tab.Owner.CreateVariableContext(folder.ItemModel);
            c.Collection.Clear();
            foreach (var kv in folder.Variables.Where(k => k.Enabled && k.Key.Length > 0)) c.Collection[kv.Key] = kv.Value;
            return c;
        }
        if (tab.Item is TreeItem item) return tab.Owner.CreateVariableContext(item);
        var ctx = new VariableContext();
        if (tab is EnvironmentsTabViewModel envTab)
        {
            foreach (var kv in envTab.Globals.Where(k => k.Enabled && k.Key.Length > 0)) ctx.Globals[kv.Key] = kv.Value;
            ctx.AddInfra(tab.Owner.Workspace);
            if (envTab.Current is PlainVariablesViewModel { IsGlobals: false } collection)
                foreach (var kv in collection.Variables.Where(k => k.Enabled && k.Key.Length > 0)) ctx.Collection[kv.Key] = kv.Value;
            if (envTab.Selected is { } edited)
                foreach (var v in edited.Variables.Where(v => v.Enabled && v.Key.Length > 0)) ctx.Environment[v.Key] = v.Current.Length > 0 ? v.Current : v.Value;
            else if (tab.Owner.ActiveEnvironment is { } active) ctx.AddEnvironment(active, tab.Owner.State.CurrentValues(active.Id));
            return ctx;
        }
        foreach (var kv in tab.Owner.Workspace.Info.Globals.Where(k => k.Enabled)) ctx.Globals[kv.Key] = kv.Value;
        ctx.AddInfra(tab.Owner.Workspace);
        if (tab.Owner.ActiveEnvironment is { } env) ctx.AddEnvironment(env, tab.Owner.State.CurrentValues(env.Id));
        return ctx;
    }

    /// <summary>Name and secret keys of the environment <see cref="Context"/> resolves against.</summary>
    public static (string? Name, HashSet<string> Secrets) EnvironmentOf(TabViewModel tab) => tab is EnvironmentsTabViewModel { Selected: { } edited }
        ? (edited.Name, [.. edited.Variables.Where(v => v.Secret).Select(v => v.Key)])
        : (tab.Owner.ActiveEnvironment?.Name, [.. tab.Owner.ActiveEnvironment?.Variables.Where(v => v.Secret).Select(v => v.Key) ?? []]);

    /// <summary>Scope label and value of <paramref name="name"/>, or null when it doesn't resolve.</summary>
    public static VariableEntry? Lookup(VariableContext ctx, string name, string? environmentName)
    {
        if (name.StartsWith('$') && FakeData.Find(name) is not null) return new(name, null, "Fake data");
        if (ctx.Local.TryGetValue(name, out var v)) return new(name, v, "Local");
        if (ctx.Data.TryGetValue(name, out v)) return new(name, v, "Data");
        if (ctx.Environment.TryGetValue(name, out v)) return new(name, v, environmentName is null ? "Environment" : $"Environment · {environmentName}");
        if (ctx.Collection.TryGetValue(name, out v)) return new(name, v, "Collection");
        return ctx.Globals.TryGetValue(name, out v) ? new(name, v, "Globals") : null;
    }

    public static List<VariableEntry> All(TabViewModel tab)
    {
        var ctx = Context(tab);
        var (env, secrets) = EnvironmentOf(tab);
        return [.. ctx.Local.Keys.Concat(ctx.Data.Keys).Concat(ctx.Environment.Keys).Concat(ctx.Collection.Keys).Concat(ctx.Globals.Keys)
            .Distinct().Order(StringComparer.OrdinalIgnoreCase).Select(n => Lookup(ctx, n, env)!)
            .Select(e => secrets.Contains(e.Name) && e.Scope.StartsWith("Environment", StringComparison.Ordinal) ? e with { Value = Mask } : e)];
    }

    public const string Mask = "••••••••";

    /// <summary><paramref name="ctx"/>, or a copy with the environment's secret values masked (for previews shown on screen).</summary>
    public static VariableContext Masked(VariableContext ctx, IReadOnlySet<string> secrets)
    {
        if (!secrets.Any(ctx.Environment.ContainsKey)) return ctx;
        var m = new VariableContext();
        foreach (var (src, dst) in new[] { (ctx.Globals, m.Globals), (ctx.Collection, m.Collection), (ctx.Environment, m.Environment), (ctx.Data, m.Data), (ctx.Local, m.Local) })
            foreach (var (k, v) in src) dst[k] = v;
        foreach (var s in secrets.Where(m.Environment.ContainsKey)) m.Environment[s] = Mask;
        return m;
    }

    /// <summary>
    /// "Insert variable ▸" with one item per variable (name, scope on the right), "Fake data…" (<see cref="ShowFakeData"/>) and
    /// "Prompt…" (<c>{{$prompt "Value"}}</c>, the label selected);
    /// <paramref name="insert"/> gets "{{name}}" and must put the caret after it.
    /// </summary>
    public static MenuItem Build(Control owner, Action<string> insert)
    {
        var root = new MenuItem { Header = "Insert variable" };
        var vars = FindTab(owner) is { } tab ? All(tab) : [];
        foreach (var group in vars.GroupBy(v => v.Scope))
        {
            if (root.Items.Count > 0) root.Items.Add(new Separator());
            foreach (var v in group)
            {
                // Avalonia's MenuItem has no free-text gesture column: the scope sits right-aligned in the header.
                var scope = new TextBlock { Text = group.Key, Margin = new Thickness(24, 0, 0, 0), Theme = AppThemes.Get("HintTextTheme") };
                DockPanel.SetDock(scope, Avalonia.Controls.Dock.Right);
                var item = new MenuItem { Header = new DockPanel { Children = { scope, new TextBlock { Text = v.Name } } } };
                if (v.Value is not null) ToolTip.SetTip(item, Truncate(v.Value, 120));
                item.Click += (_, _) => insert("{{" + v.Name + "}}");
                root.Items.Add(item);
            }
        }
        if (root.Items.Count > 0) root.Items.Add(new Separator());
        var fake = new MenuItem { Header = "Fake data…" };
        ToolTip.SetTip(fake, "Generated values: ids, dates, names, emails, addresses, numbers…");
        fake.Click += (_, _) => Dispatcher.UIThread.Post(() => ShowFakeData(owner, insert)); // after the context menu closed
        root.Items.Add(fake);
        var prompt = new MenuItem { Header = "Prompt…" };
        ToolTip.SetTip(prompt, "A value asked when the request is sent (one-time codes, logins)");
        prompt.Click += (_, _) =>
        {
            const string Head = "{{$prompt \"", Label = "Value";
            var at = owner switch { TextBox b => Math.Min(b.SelectionStart, b.SelectionEnd), TextEditor e => e.SelectionStart, _ => -1 };
            insert(Head + Label + "\"}}");
            if (at < 0) return;
            if (owner is TextBox box) (box.SelectionStart, box.SelectionEnd) = (at + Head.Length, at + Head.Length + Label.Length);
            else if (owner is TextEditor editor) editor.Select(at + Head.Length, Label.Length);
        };
        root.Items.Add(prompt);
        return root;
    }

    /// <summary>
    /// The fake-data picker at the pointer: a search box over the generators grouped by category, each row with its usage, a fresh
    /// sample and its description. Picking one inserts <c>{{$name}}</c>; placeholder arguments are left selected for editing.
    /// Up/Down choose, Enter inserts, Esc closes.
    /// </summary>
    public static void ShowFakeData(Control owner, Action<string> insert)
    {
        var search = new TextBox { PlaceholderText = "Search fake data", Theme = AppThemes.Get("SearchBoxTheme"), Margin = new Thickness(0, 0, 0, 8) };
        var list = new ListBox { Theme = AppThemes.Get("FlatListTheme"), Width = 480, Height = 380 };
        DockPanel.SetDock(search, Avalonia.Controls.Dock.Top);
        var flyout = new Flyout { Content = new DockPanel { Children = { search, list } }, Placement = PlacementMode.Pointer };
        var samples = new Dictionary<FakeGenerator, string>();

        void Accept(FakeGenerator g)
        {
            flyout.Hide();
            var at = owner switch { TextBox b => Math.Min(b.SelectionStart, b.SelectionEnd), TextEditor e => e.SelectionStart, _ => -1 };
            insert(g.Example);
            if (g.Placeholder.Length == 0 || at < 0) return;
            var start = at + 3 + g.Name.Length; // after "{{$name "
            if (owner is TextBox box) (box.SelectionStart, box.SelectionEnd) = (start, start + g.Placeholder.Length);
            else if (owner is TextEditor editor) editor.Select(start, g.Placeholder.Length);
        }

        ListBoxItem Row(FakeGenerator g)
        {
            var sample = samples.TryGetValue(g, out var cached) ? cached : samples[g] = Truncate(g.Sample().ReplaceLineEndings(" "), 60);
            var value = new TextBlock
            {
                Text = sample, Theme = AppThemes.Get("MonoHintTextTheme"), MaxWidth = 200, TextWrapping = Avalonia.Media.TextWrapping.NoWrap,
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            };
            DockPanel.SetDock(value, Avalonia.Controls.Dock.Right);
            var text = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = g.Args.Length == 0 ? g.Name : g.Name + " " + g.Args, Theme = AppThemes.Get("MonoTextTheme") },
                    new TextBlock { Text = g.Description, Theme = AppThemes.Get("HintTextTheme") },
                },
            };
            var row = new ListBoxItem { Content = new DockPanel { Children = { value, text } }, Tag = g };
            ToolTip.SetTip(row, g.Example);
            row.Tapped += (_, _) => Accept(g);
            return row;
        }

        void Fill()
        {
            var q = search.Text?.Trim() ?? "";
            var items = new List<ListBoxItem>();
            foreach (var group in FakeData.All.Where(g => g.Name != Prompts.Name).Where(g => q.Length == 0 || g.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                         || g.Description.Contains(q, StringComparison.OrdinalIgnoreCase) || g.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
                         .GroupBy(g => g.Category))
            {
                items.Add(new ListBoxItem { IsEnabled = false, Content = new TextBlock { Text = group.Key, Theme = AppThemes.Get("FieldLabelTheme") } });
                items.AddRange(group.Select(Row));
            }
            list.ItemsSource = items;
            list.SelectedIndex = items.Count > 1 ? 1 : -1;
        }

        void Move(int step)
        {
            if (list.ItemsSource is not List<ListBoxItem> items) return;
            for (var i = list.SelectedIndex + step; i >= 0 && i < items.Count; i += step)
                if (items[i].IsEnabled) { list.SelectedIndex = i; list.ScrollIntoView(i); return; }
        }

        search.TextChanged += (_, _) => Fill();
        search.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            switch (e.Key)
            {
                case Key.Down: Move(1); break;
                case Key.Up: Move(-1); break;
                case Key.Enter when list.SelectedItem is ListBoxItem { Tag: FakeGenerator g }: Accept(g); break;
                case Key.Escape: flyout.Hide(); break;
                default: return;
            }
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        flyout.Opened += (_, _) => Dispatcher.UIThread.Post(() => search.Focus());
        Fill();
        flyout.ShowAt(owner, showAtPointer: true);
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>Replaces the selection in <paramref name="box"/> with <paramref name="text"/> and puts the caret after it.</summary>
    /// <summary>
    /// "Extract to variable…" (<paramref name="replace"/> set: the selection becomes <c>{{name}}</c>) or "Set as variable…" (read-only
    /// text) for a selection: <see cref="TabViewModel.ExtractVariableAsync"/>. Null without a selection or a tab.
    /// </summary>
    public static MenuItem? Extract(Control owner, string? selection, Action<string>? replace)
    {
        if (string.IsNullOrWhiteSpace(selection) || FindTab(owner) is not { } tab) return null;
        var item = new MenuItem { Header = replace is null ? "Set as variable…" : "Extract to variable…" };
        ToolTip.SetTip(item, replace is null ? "Save the selected text as a variable" : "Save the selected text as a variable and put {{name}} in its place");
        item.Click += (_, _) => Dispatcher.UIThread.Post(() => _ = tab.ExtractVariableAsync(selection, replace)); // after the menu closed
        return item;
    }

    /// <summary>"Set token…" for the <c>{{token}}</c> under the pointer or caret: <see cref="TabViewModel.SetVariableValueAsync"/>. Null when there
    /// is nothing to set (no token, a dynamic one, a value of this send only) and in the Variables tab, where the value is right there.</summary>
    public static MenuItem? SetValue(Control owner, VariableToken? token)
    {
        if (token is not { State: VariableState.Defined or VariableState.Secret or VariableState.Undefined } || token.Info?.Scope is "Local" or "Data"
            || token.Name.StartsWith('$') || token.Name.Any(char.IsWhiteSpace) || FindTab(owner) is not { } tab || tab is EnvironmentsTabViewModel) return null;
        var item = new MenuItem { Header = new TextBlock { Text = $"{(token.Info is null ? "Add" : "Set")} {Truncate(token.Name, 40)}…" } }; // a TextBlock: no access keys from _
        ToolTip.SetTip(item, "Change the variable's value without leaving this tab");
        item.Click += (_, _) => Dispatcher.UIThread.Post(() => _ = tab.SetVariableValueAsync(token.Name, token.Info?.Scope)); // after the menu closed
        return item;
    }

    /// <summary>Replaces <paramref name="box"/>'s current selection, captured now, later (after a dialog took the focus).</summary>
    public static Action<string> ReplaceLater(TextBox box)
    {
        var (start, end, text) = (Math.Min(box.SelectionStart, box.SelectionEnd), Math.Max(box.SelectionStart, box.SelectionEnd), box.Text ?? "");
        return v =>
        {
            if (box.Text != text) return; // edited meanwhile: the selection no longer stands where it was
            box.Text = text[..start] + v + text[end..];
            box.CaretIndex = start + v.Length;
        };
    }

    /// <summary>The menu of a variable text box outside a grid (the URL, auth fields): Cut, Copy, Paste, Extract to variable… and Insert variable.</summary>
    public static void FillBox(ItemsControl menu, TextBox box)
    {
        var mod = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        MenuItem Item(string header, Action action, Key key, bool enabled)
        {
            var item = new MenuItem { Header = header, InputGesture = new KeyGesture(key, mod), IsEnabled = enabled };
            item.Click += (_, _) => action();
            return item;
        }
        menu.Items.Add(Item("Cut", box.Cut, Key.X, box.CanCut));
        menu.Items.Add(Item("Copy", box.Copy, Key.C, box.CanCopy));
        menu.Items.Add(Item("Paste", box.Paste, Key.V, box.CanPaste));
        menu.Items.Add(new Separator());
        if (SetValue(box, VariableHighlight.TokenOf(box)) is { } set) menu.Items.Add(set);
        if (!box.IsReadOnly && Extract(box, box.SelectedText, ReplaceLater(box)) is { } extract) menu.Items.Add(extract);
        if (!box.IsReadOnly) menu.Items.Add(Build(box, v => InsertInto(box, v)));
    }

    public static void InsertInto(TextBox box, string text)
    {
        var at = Math.Min(box.SelectionStart, box.SelectionEnd);
        box.SelectedText = text;
        box.CaretIndex = at + text.Length;
        box.ClearSelection();
        box.Focus();
    }
}

/// <summary>Common HTTP header names and values for autocomplete.</summary>
public static class HttpHeaders
{
    public static string[] Names { get; } =
    [
        "Accept", "Accept-Charset", "Accept-Encoding", "Accept-Language", "Authorization", "Cache-Control", "Connection",
        "Content-Disposition", "Content-Encoding", "Content-Language", "Content-Length", "Content-Type", "Cookie", "Date", "DNT",
        "Expect", "Forwarded", "From", "Host", "If-Match", "If-Modified-Since", "If-None-Match", "If-Range", "If-Unmodified-Since",
        "Origin", "Pragma", "Prefer", "Range", "Referer", "TE", "Upgrade", "User-Agent", "Via", "X-API-Key", "X-Correlation-ID",
        "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Request-ID", "X-Requested-With",
    ];

    static readonly string[] MediaTypes =
    [
        "application/json", "application/xml", "application/x-www-form-urlencoded", "multipart/form-data", "text/plain", "text/html",
        "text/xml", "text/csv", "application/octet-stream", "application/graphql", "application/problem+json", "application/ld+json",
        "application/javascript", "application/pdf",
    ];

    public static IReadOnlyList<string>? ValuesFor(string? header) => header?.Trim().ToLowerInvariant() switch
    {
        "content-type" => MediaTypes,
        "accept" => ["*/*", .. MediaTypes],
        "accept-encoding" => ["gzip, deflate, br", "gzip", "deflate", "br", "identity"],
        "cache-control" => ["no-cache", "no-store", "max-age=0", "must-revalidate"],
        "connection" => ["keep-alive", "close"],
        "accept-language" => ["en-US,en;q=0.9", "*"],
        _ => null,
    };

    /// <summary>Binding converter: header name → value suggestions.</summary>
    public static IValueConverter ValuesConverter { get; } = new FuncValueConverter<string?, IReadOnlyList<string>?>(ValuesFor);
}

/// <summary>
/// <c>views:Suggest.Source="{...}"</c> on a TextBox: a lightweight autocomplete flyout (prefix matches first, then substring).
/// Up/Down choose, Enter/Tab accept, Esc closes, Ctrl+Space shows all. One shared flyout serves every text box.
/// </summary>
public static class Suggest
{
    public static readonly AttachedProperty<IEnumerable?> SourceProperty =
        AvaloniaProperty.RegisterAttached<TextBox, IEnumerable?>("Source", typeof(Suggest));

    public static IEnumerable? GetSource(TextBox box) => box.GetValue(SourceProperty);
    public static void SetSource(TextBox box, IEnumerable? value) => box.SetValue(SourceProperty, value);

    static Flyout? _flyout;
    static ListBox? _list;
    static TextBox? _target;
    static bool _accepting;

    static Suggest() => SourceProperty.Changed.AddClassHandler<TextBox>((box, e) =>
    {
        if ((e.OldValue is null) == (e.NewValue is null)) return;
        if (e.NewValue is null)
        {
            box.TextChanged -= OnTextChanged;
            box.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
            box.LostFocus -= OnLostFocus;
            return;
        }
        box.TextChanged += OnTextChanged;
        box.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel); // before the TextBox moves the caret
        box.LostFocus += OnLostFocus;
    });

    static void EnsureFlyout()
    {
        if (_flyout is not null) return;
        _list = new ListBox { Focusable = false, MaxHeight = 240, MinWidth = 220 };
        _list.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { Content: string s }) Accept(s);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Transient: stays open while typing, light-dismisses on clicks elsewhere; the text box keeps focus.
        _flyout = new Flyout { Content = _list, Placement = PlacementMode.BottomEdgeAlignedLeft, ShowMode = FlyoutShowMode.Transient };
        _flyout.Closed += (_, _) => _target = null;
    }

    static void OnTextChanged(object? sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender!;
        if (_accepting || !box.IsFocused) return;
        var text = (box.Text ?? "").Trim();
        var source = GetSource(box)?.Cast<string>() ?? [];
        var matches = text.Length == 0 ? [] : source.Where(s => s.StartsWith(text, StringComparison.OrdinalIgnoreCase))
            .Concat(source.Where(s => !s.StartsWith(text, StringComparison.OrdinalIgnoreCase) && s.Contains(text, StringComparison.OrdinalIgnoreCase)))
            .Where(s => !s.Equals(text, StringComparison.OrdinalIgnoreCase)).Take(10).ToList();
        if (matches.Count == 0) Close();
        else Show(box, matches);
    }

    /// <summary>Shows every suggestion for <paramref name="box"/> (e.g. on Ctrl+Space).</summary>
    public static void ShowAll(TextBox box)
    {
        if (GetSource(box)?.Cast<string>().ToList() is { Count: > 0 } all) Show(box, all);
    }

    static void Show(TextBox box, List<string> items)
    {
        EnsureFlyout();
        _list!.ItemsSource = items;
        _list.SelectedIndex = 0;
        if (_target != box || !_flyout!.IsOpen)
        {
            _flyout!.Hide();
            _flyout.OverlayInputPassThroughElement = box; // clicks in the box don't dismiss
            _flyout.ShowAt(box);
        }
        _target = box;
    }

    static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control)
        {
            ShowAll((TextBox)sender!);
            e.Handled = true;
            return;
        }
        if (_flyout is not { IsOpen: true } || _target != sender) return;
        switch (e.Key)
        {
            case Key.Down: _list!.SelectedIndex = Math.Min(_list.SelectedIndex + 1, _list.ItemCount - 1); _list.ScrollIntoView(_list.SelectedIndex); break;
            case Key.Up: _list!.SelectedIndex = Math.Max(_list.SelectedIndex - 1, 0); _list.ScrollIntoView(_list.SelectedIndex); break;
            case Key.Enter or Key.Tab when _list!.SelectedItem is string s: Accept(s); if (e.Key == Key.Tab) return; break;
            case Key.Escape: Close(); break;
            default: return;
        }
        e.Handled = true;
    }

    static void OnLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_target == sender) Close();
    }

    static void Accept(string value)
    {
        if (_target is not { } box) return;
        _accepting = true;
        box.Text = value;
        box.CaretIndex = value.Length;
        _accepting = false;
        Close();
    }

    static void Close()
    {
        _flyout?.Hide();
        _target = null;
    }
}

/// <summary>Small converters used by the request editor views (referenced with x:Static).</summary>
public static class EditorConverters
{
    /// <summary>CodeTarget → "C# HttpClient" etc.</summary>
    public static IValueConverter CodeTargetName { get; } =
        new FuncValueConverter<object?, object?>(v => v is Core.CodeGen.CodeTarget t ? Core.CodeGen.CodeGenerator.DisplayName(t) : v);

    /// <summary>Multi-line text → its first line, truncated (history menus).</summary>
    public static IValueConverter OneLine { get; } =
        new FuncValueConverter<object?, object?>(v => v is string s ? VariableMenu.Truncate(s.Split('\n')[0].Trim(), 80) : v);

    /// <summary>true → 2* column/row, false → 0 (collapses a star-sized pane next to a 3* one).</summary>
    public static IValueConverter StarWhenTrue { get; } =
        new FuncValueConverter<object?, GridLength>(v => v is true ? new GridLength(2, GridUnitType.Star) : new GridLength(0));
}

/// <summary>
/// <c>views:DropDown.OpensMenu="True"</c>: a left click opens the button's ContextMenu below it.
/// New views can use <c>Button.Flyout</c> with a <c>MenuFlyout</c> instead, which does this natively.
/// </summary>
public static class DropDown
{
    public static readonly AttachedProperty<bool> OpensMenuProperty =
        AvaloniaProperty.RegisterAttached<Button, bool>("OpensMenu", typeof(DropDown));

    static DropDown() => OpensMenuProperty.Changed.AddClassHandler<Button>((b, e) =>
    {
        if (e.NewValue is true) b.Click += (_, _) => Open(b);
    });

    public static bool GetOpensMenu(Button b) => b.GetValue(OpensMenuProperty);
    public static void SetOpensMenu(Button b, bool value) => b.SetValue(OpensMenuProperty, value);

    public static void Open(Control owner)
    {
        if (owner.ContextMenu is not { } menu) return;
        menu.Placement = PlacementMode.Bottom;
        menu.Open(owner);
    }
}
