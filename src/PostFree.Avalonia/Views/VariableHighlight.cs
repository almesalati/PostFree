using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public enum VariableState { Defined, Secret, Undefined, Dynamic, Prompt }

/// <summary>A <c>{{name}}</c> occurrence: text range, name, how it resolves (<see cref="Info"/> is null when it doesn't).</summary>
public sealed record VariableToken(int Start, int Length, string Name, VariableState State, VariableEntry? Info)
{
    public bool Contains(int index) => index >= Start && index < Start + Length;
}

/// <summary>Classifies <c>{{names}}</c> against one tab's variables; built once per highlight pass (the context is not free).</summary>
public sealed partial class VariableResolver(TabViewModel tab)
{
    readonly VariableContext _ctx = VariableMenu.Context(tab);
    readonly (string? Name, HashSet<string> Secrets) _env = VariableMenu.EnvironmentOf(tab);

    public void Scan(string text, int offset, List<VariableToken> into)
    {
        foreach (Match m in Pattern().Matches(text)) into.Add(Classify(offset + m.Index, m.Length, m.Groups[1].Value));
    }

    // Mirrors VariableContext.Resolve: known $fake data generates, any other name (an unknown $name too) is looked up,
    // and a plain name with whitespace inside never resolves.
    VariableToken Classify(int start, int length, string name)
    {
        if (name.StartsWith('$') && FakeData.Find(name) is not null) return new(start, length, name, VariableState.Dynamic, null);
        if (IsPrompt(name)) return new(start, length, name, VariableState.Prompt, null); // asked at send time, never on hover
        var info = name.Any(char.IsWhiteSpace) ? null : VariableMenu.Lookup(_ctx, name, _env.Name);
        if (info?.Value is { } raw && raw.Contains("{{", StringComparison.Ordinal)) // nested: show what it sends
            info = info with { Value = $"{raw}  →  {VariableMenu.Masked(_ctx, _env.Secrets).Resolve(raw)}" }; // secrets stay masked
        var state = info is null ? VariableState.Undefined
            : info.Scope.StartsWith("Environment", StringComparison.Ordinal) && _env.Secrets.Contains(name)
                ? VariableState.Secret : VariableState.Defined;
        return new(start, length, name, state, info);
    }

    static bool IsPrompt(string name) => name.StartsWith("$prompt", StringComparison.Ordinal) && (name.Length == 7 || char.IsWhiteSpace(name[7]));

    /// <summary>The label of a <c>{{$prompt "Label" …}}</c> token (its name without the braces).</summary>
    internal static string PromptLabel(string name) => Prompts.Find("{{" + name + "}}") is [var f, ..] ? f.Label : "a value";

    // Spaces allowed inside: dynamic tokens take arguments ({{$uuid v7}}); a plain name with spaces never resolves (undefined).
    [GeneratedRegex(@"\{\{\s*([^{}]+?)\s*\}\}")]
    private static partial Regex Pattern();
}

/// <summary>
/// <c>views:VariableHighlight.IsEnabled="True"</c> on a TextBox (single- or multi-line): each <c>{{variable}}</c> gets a tinted
/// rounded marker drawn behind the text (defined: accent, dynamic <c>{{$…}}</c>: its own colour, undefined: red underline),
/// recomputed 150 ms after typing stops in one pass for every pending box. Hover shows value (secrets masked) and scope;
/// Ctrl+Click (Cmd+Click on macOS) edits it where it's defined. Code editors use <see cref="VariableColorizer"/> (on by default).
/// </summary>
public static class VariableHighlight
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsEnabled", typeof(VariableHighlight));

    public static bool GetIsEnabled(Control c) => c.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(Control c, bool value) => c.SetValue(IsEnabledProperty, value);

    static readonly string ClickModifier = OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";
    static readonly ConditionalWeakTable<TextBox, Marks> Boxes = [];
    static readonly ConditionalWeakTable<WorkspaceViewModel, object> Watched = [];
    static readonly ConditionalWeakTable<TabViewModel, object> WatchedTabs = [];
    static readonly HashSet<Marks> Pending = [];
    static DispatcherTimer? _timer;

    /// <summary>Raised when the variables in scope may have changed (active environment switched): highlights recompute.</summary>
    internal static event Action? Refresh;

    static VariableHighlight()
    {
        IsEnabledProperty.Changed.AddClassHandler<TextBox>((box, e) =>
        {
            if (Boxes.TryGetValue(box, out var old))
            {
                old.Unhook();
                Boxes.Remove(box);
                VariableCompletion.Detach(box);
                box.ContextRequested -= OnBoxContext;
            }
            if (e.NewValue is not true) return;
            Boxes.Add(box, new Marks(box));
            box.ContextRequested += OnBoxContext;
            VariableCompletion.Attach(box); // Ctrl+Space / {{ suggest the same names the marks resolve
        });
        _ = Task.Run(() => FakeData.Names.Count); // its first use builds the generators (~200 ms): not on the UI thread
        // Saved folder/collection variables, script-set environment values, remote changes.
        WeakReferenceMessenger.Default.Register<WorkspaceChanged>(Recipient, (_, _) => RequestRefresh());
    }

    /// <summary>The resolver for the tab hosting <paramref name="c"/> (shared through <paramref name="cache"/> within a pass).</summary>
    internal static VariableResolver? ResolverFor(Control c, Dictionary<TabViewModel, VariableResolver>? cache = null)
    {
        if (VariableMenu.FindTab(c) is not { } tab) return null;
        if (cache?.TryGetValue(tab, out var r) == true) return r;
        if (tab is EnvironmentsTabViewModel or FolderTabViewModel && WatchedTabs.TryAdd(tab, WatchedTabs))
        {
            // Unsaved edits in an editor tab resolve that tab's own highlights (VariableMenu.Context): recolour as rows change.
            if (tab is EnvironmentsTabViewModel envTab)
            {
                envTab.Environments.Changed += (_, _) => RequestRefresh();
                envTab.Globals.Changed += (_, _) => RequestRefresh();
                envTab.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(EnvironmentsTabViewModel.Selected)) RequestRefresh(); };
            }
            else ((FolderTabViewModel)tab).Variables.Changed += (_, _) => RequestRefresh();
        }
        if (Watched.TryAdd(tab.Owner, Watched))
        {
            // Static handlers: the workspace holds nothing of ours. Environment edits rebuild EnvironmentOptions on save.
            tab.Owner.PropertyChanged += OnOwnerChanged;
            tab.Owner.EnvironmentOptions.CollectionChanged += (_, _) => RequestRefresh();
        }
        r = new VariableResolver(tab);
        cache?.Add(tab, r);
        return r;
    }

    /// <summary>Right-click in a variable box outside a grid (a grid's cells have the grid's menu): <see cref="VariableMenu.FillBox"/>.</summary>
    static void OnBoxContext(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not TextBox box || box.FindAncestorOfType<KeyValueGrid>() is not null || VariableMenu.FindTab(box) is null) return;
        var menu = new ContextMenu();
        VariableMenu.FillBox(menu, box);
        box.ContextMenu = menu;
        menu.Open(box);
        e.Handled = true;
    }

    static void OnOwnerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedEnvironment)) RequestRefresh();
    }

    static readonly object Recipient = new();
    static int _refreshQueued;

    /// <summary>One <see cref="Refresh"/> per burst (environment list rebuilt, saves, script or remote changes), on the UI thread.</summary>
    static void RequestRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = 0;
            Refresh?.Invoke();
        }, DispatcherPriority.Background);
    }

    internal static string Tip(VariableToken t) => t.State switch
    {
        VariableState.Undefined => $"{{{{{t.Name}}}}} is not defined\n{ClickModifier}+Click to add it to an environment",
        VariableState.Dynamic => $"{FakeData.Describe(t.Name)}\nGenerated per request",
        VariableState.Prompt => $"Asks for a value when sent: {VariableResolver.PromptLabel(t.Name)}",
        VariableState.Secret => $"{{{{{t.Name}}}}} = ••••••••\n{t.Info!.Scope} · secret · {ClickModifier}+Click to edit",
        _ => $"{{{{{t.Name}}}}} = {(t.Info!.Value is { Length: > 0 } v ? VariableMenu.Truncate(v, 200) : "(empty)")}\n{t.Info.Scope} · {ClickModifier}+Click to edit",
    };

    /// <summary>Ctrl+Click on <paramref name="t"/>: opens the variable where it's defined. True when handled.</summary>
    internal static bool TryEdit(Control owner, PointerPressedEventArgs e, VariableToken? t)
    {
        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (t is null or { State: VariableState.Dynamic or VariableState.Prompt } || e.KeyModifiers != command
            || !e.GetCurrentPoint(owner).Properties.IsLeftButtonPressed || VariableMenu.FindTab(owner) is not { } tab)
            return false;
        tab.EditVariable(t.Name, t.Info?.Scope);
        e.Handled = true;
        return true;
    }

    /// <summary>The token the pointer is on (a right-click's), else the one at the caret.</summary>
    internal static VariableToken? TokenOf(TextBox box) => Boxes.TryGetValue(box, out var marks) ? marks.Current : null;

    static void Schedule(Marks m)
    {
        Pending.Add(m);
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => Flush());
        _timer.Stop();
        _timer.Start();
    }

    static void Flush()
    {
        _timer!.Stop();
        var t = Perf.Now;
        var cache = new Dictionary<TabViewModel, VariableResolver>();
        foreach (var m in Pending) m.Update(cache);
        Pending.Clear();
        Perf.Log("variable highlight", t);
    }

    /// <summary>
    /// One text box's markers: a layer inserted under the TextPresenter in its template panel once the box has a token, so it
    /// draws behind the text, scrolls and clips with it, and is recycled with the box (the adorner layer would paint over overlays).
    /// </summary>
    sealed class Marks : Control
    {
        readonly TextBox _box;
        readonly List<VariableToken> _tokens = [];
        TextPresenter? _presenter;
        string? _tip;
        VariableToken? _tipToken;
        IDisposable? _tipOverride;

        public Marks(TextBox box)
        {
            _box = box;
            IsHitTestVisible = false;
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
            ToolTip.SetShowDelay(box, 250);
            box.TextChanged += OnTextChanged;
            box.AttachedToVisualTree += OnAttached;
            box.DetachedFromVisualTree += OnDetached;
            box.TemplateApplied += OnTemplateApplied;
            box.PointerEntered += OnPointerEntered;
            box.PointerExited += OnPointerExited;
            box.AddHandler(PointerMovedEvent, OnPointerMoved, handledEventsToo: true);
            box.AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel); // before the TextBox moves the caret
            box.Classes.CollectionChanged += OnClasses;
            box.DataContextChanged += OnDataContextChanged;
            box.PropertyChanged += OnBoxChanged;
            if (TopLevel.GetTopLevel(box) is not null) OnAttached(null, null);
        }

        public void Unhook()
        {
            _box.TextChanged -= OnTextChanged;
            _box.AttachedToVisualTree -= OnAttached;
            _box.DetachedFromVisualTree -= OnDetached;
            _box.TemplateApplied -= OnTemplateApplied;
            _box.PointerEntered -= OnPointerEntered;
            _box.PointerExited -= OnPointerExited;
            _box.RemoveHandler(PointerMovedEvent, OnPointerMoved);
            _box.RemoveHandler(PointerPressedEvent, OnPointerPressed);
            _box.Classes.CollectionChanged -= OnClasses;
            _box.DataContextChanged -= OnDataContextChanged;
            _box.PropertyChanged -= OnBoxChanged;
            OnDetached(null, null);
            SetTip(null);
            (Parent as Panel)?.Children.Remove(this);
        }

        void OnAttached(object? sender, VisualTreeAttachmentEventArgs? e)
        {
            Refresh -= OnRefresh;
            Refresh += OnRefresh;
            Schedule(this);
        }

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs? e)
        {
            Refresh -= OnRefresh;
            Pending.Remove(this);
        }

        void OnRefresh() => Schedule(this);

        public VariableToken? Current
        {
            get
            {
                if (Hidden) return null;
                Update([]); // a menu can open before the pass after typing ran
                return _tipToken ?? _tokens.Find(t => t.Contains(_box.CaretIndex));
            }
        }

        string? Search => SearchMatch.GetText(_box);

        void OnBoxChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == SearchMatch.TextProperty && TopLevel.GetTopLevel(_box) is not null) ShowLayer();
        }

        /// <summary>Puts the layer under the text once there is something to draw, and redraws it.</summary>
        void ShowLayer()
        {
            if ((_tokens.Count > 0 || !string.IsNullOrEmpty(Search)) && Parent is null && Presenter() is { } p && p.GetVisualParent() is Panel panel)
                panel.Children.Insert(panel.Children.IndexOf(p), this);
            InvalidateVisual();
        }

        // A recycled row or reused view with the same text may now resolve against another tab's variables.
        void OnDataContextChanged(object? sender, EventArgs e)
        {
            SetTip(null);
            if (TopLevel.GetTopLevel(_box) is not null) Schedule(this);
        }

        void OnTemplateApplied(object? sender, TemplateAppliedEventArgs e)
        {
            (Parent as Panel)?.Children.Remove(this);
            _presenter = null;
            Schedule(this);
        }

        void OnClasses(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => InvalidateVisual();
        void OnPointerEntered(object? sender, PointerEventArgs e) => Schedule(this); // variables may have changed since the last pass

        void OnTextChanged(object? sender, TextChangedEventArgs e)
        {
            // Old markers would sit on shifted text (or a recycled row's previous value): drop them now, redraw when typing pauses.
            SetTip(null);
            if (_tokens.Count > 0 || !string.IsNullOrEmpty(Search))
            {
                _tokens.Clear();
                InvalidateVisual();
            }
            if (TopLevel.GetTopLevel(_box) is not null) Schedule(this);
        }

        public void Update(Dictionary<TabViewModel, VariableResolver> cache)
        {
            _tokens.Clear();
            var text = _box.Text ?? "";
            if (text.Contains("{{", StringComparison.Ordinal)) ResolverFor(_box, cache)?.Scan(text, 0, _tokens);
            ShowLayer();
        }

        /// <summary>Masked secret cells and password boxes show neither markers nor values.</summary>
        bool Hidden => _box.PasswordChar != default || _box.Classes.Contains("masked");

        TextPresenter? Presenter() => _presenter ??= _box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();

        VariableToken? TokenAt(PointerEventArgs e)
        {
            if (_tokens.Count == 0 || Hidden || Presenter() is not { } p) return null;
            var hit = p.TextLayout.HitTestPoint(e.GetPosition(p));
            if (!hit.IsInside) return null;
            var index = hit.CharacterHit.FirstCharacterIndex;
            return _tokens.Find(t => t.Contains(index));
        }

        void OnPointerExited(object? sender, PointerEventArgs e) => SetTip(null);

        // The tip (a fake-data sample for {{$…}}) is built once per token, not per pointer move.
        void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            var t = TokenAt(e);
            if (t == _tipToken) return; // records: the same token from a later pass compares equal
            _tipToken = t;
            SetTip(t is null ? null : Tip(t));
        }

        void OnPointerPressed(object? sender, PointerPressedEventArgs e) => TryEdit(_box, e, TokenAt(e));

        /// <summary>Our tip sits above the box's own (local or bound) ToolTip.Tip and gives it back when the pointer leaves a token.</summary>
        void SetTip(string? tip)
        {
            if (tip is null) _tipToken = null;
            if (tip == _tip) return;
            _tip = tip;
            _tipOverride?.Dispose();
            _tipOverride = tip is null ? null : _box.SetValue(ToolTip.TipProperty, tip, BindingPriority.Animation);
        }

        public override void Render(DrawingContext dc)
        {
            if (Hidden || Presenter() is not { } p || p.TranslatePoint(default, this) is not { } origin
                || Brush("VariableDefinedBackgroundBrush") is not { } defined || Brush("VariableDynamicBackgroundBrush") is not { } dynamic
                || Brush("VariableUndefinedBrush") is not { } undefined)
                return;
            var length = (_box.Text ?? "").Length;
            foreach (var t in _tokens)
            {
                if (t.Start + t.Length > length) continue;
                foreach (var r in p.TextLayout.HitTestTextRange(t.Start, t.Length)) // one rect per wrapped line
                {
                    if (r.Width <= 0) continue;
                    var rect = new Rect(origin.X + r.X - 1, origin.Y + r.Y, r.Width + 2, r.Height);
                    if (t.State == VariableState.Undefined)
                        dc.DrawRectangle(undefined, null, new Rect(rect.Left + 1, rect.Bottom - 1.5, rect.Width - 2, 1.5));
                    else dc.DrawRectangle(t.State is VariableState.Dynamic or VariableState.Prompt ? dynamic : defined, null, rect, 3, 3);
                }
            }
            foreach (var (start, count) in SearchMatch.In(_box.Text, Search))
                foreach (var r in p.TextLayout.HitTestTextRange(start, count))
                    dc.DrawRectangle(Brush("SearchMatchBackgroundBrush"), null, new Rect(origin.X + r.X, origin.Y + r.Y, r.Width, r.Height), 2, 2);
        }

        IBrush? Brush(string key) => _box.TryFindResource(key, _box.ActualThemeVariant, out var value) ? value as IBrush : null;
    }
}
