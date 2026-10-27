using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.Shortcuts;

namespace PostFree.Desktop.ViewModels;

/// <summary>One area of the Keyboard preferences list.</summary>
public sealed record KeyboardShortcutGroup(string Area, IReadOnlyList<KeyboardShortcutRow> Rows);

/// <summary>
/// Preferences → Keyboard: every shortcut by area with its keys; record a new chord (the view captures it, Esc cancels), reset one
/// or all. A change applies at once (<see cref="AppShortcuts.KeysChanged"/>) and is saved in <see cref="Preferences.KeyOverrides"/>;
/// a chord that clashes with another shortcut in the same area or a window-level one waits on the row for "Use anyway".
/// </summary>
public sealed partial class KeyboardPreferencesViewModel : ObservableObject
{
    readonly AppSettings _settings;
    readonly Action _save;
    readonly List<Shortcut> _all = [.. AppShortcuts.All];
    readonly List<KeyboardShortcutRow> _rows;

    public KeyboardPreferencesViewModel() : this(AppSettings.Current ?? new()) { }

    /// <param name="save">Persists the settings; defaults to <see cref="AppSettings.Save"/>.</param>
    public KeyboardPreferencesViewModel(AppSettings settings, Action? save = null)
    {
        _settings = settings;
        _save = save ?? settings.Save;
        // One row per action: the sidebar's "Search the sidebar" entry is the window's FocusSidebarSearch.
        _rows = [.. _all.DistinctBy(s => s.Action).Select(s => new KeyboardShortcutRow(this, s))];
        Refresh();
    }

    internal Dictionary<string, string> Overrides => _settings.Preferences.KeyOverrides;

    [ObservableProperty] public partial string Filter { get; set; } = "";

    [ObservableProperty] public partial IReadOnlyList<KeyboardShortcutGroup> Groups { get; private set; } = [];

    /// <summary>The row waiting for a key chord, or null.</summary>
    [ObservableProperty] public partial KeyboardShortcutRow? Recording { get; private set; }

    /// <summary>Clashes between the saved keys, one line each ("Ctrl+K: Save request (Request) and Sync workspace (Workspace)").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConflicts))]
    public partial IReadOnlyList<string> Conflicts { get; private set; } = [];

    public bool HasConflicts => Conflicts.Count > 0;

    [ObservableProperty] public partial bool HasOverrides { get; private set; }

    partial void OnFilterChanged(string value) => ApplyFilter();

    internal void ToggleRecording(KeyboardShortcutRow row)
    {
        var wasRecording = Recording == row;
        CancelRecording();
        if (wasRecording || !row.CanRebind) return;
        row.Discard();
        row.IsRecording = true;
        Recording = row;
    }

    public void CancelRecording()
    {
        if (Recording is { } row) row.IsRecording = false;
        Recording = null;
    }

    /// <summary>The chord pressed while <see cref="Recording"/>, as keys text ("Ctrl+Shift+K"; the view formats it).</summary>
    public void Capture(string chord)
    {
        if (Recording is not { } row) return;
        if (TypesText(chord) && Normalize(chord) != Normalize(row.Shortcut.DefaultKeys))
        {
            row.Message = "Add Ctrl or Alt: a plain key would fire while typing.";
            return; // still recording
        }
        CancelRecording();
        if (ClashesOf(row.Shortcut, chord) is { Count: > 0 } clashes)
        {
            row.Pending = chord;
            row.Message = "Also used by " + string.Join(", ", clashes.Select(s => $"{s.Action} ({s.Area})")) + ".";
        }
        else Set(row.Shortcut, chord);
    }

    internal void UsePending(KeyboardShortcutRow row)
    {
        if (row.Pending is not { } chord) return;
        row.Discard();
        Set(row.Shortcut, chord);
    }

    internal void Reset(KeyboardShortcutRow row)
    {
        row.Discard();
        Set(row.Shortcut, null);
    }

    [RelayCommand]
    async Task ResetAllAsync()
    {
        if (!await Ui.ConfirmAsync("Reset all shortcuts", "Every shortcut goes back to its default keys.", "Reset all")) return;
        ResetAll();
    }

    public void ResetAll()
    {
        CancelRecording();
        foreach (var row in _rows) row.Discard();
        Overrides.Clear();
        Saved();
    }

    /// <summary>The other shortcuts that would clash if <paramref name="shortcut"/> used <paramref name="chord"/>.</summary>
    public List<Shortcut> ClashesOf(Shortcut shortcut, string chord)
    {
        var trial = new Dictionary<string, string>(Overrides) { [shortcut.Action] = chord };
        return [.. AppShortcuts.Conflicts(_all, trial)
            .Where(c => c.A.Action == shortcut.Action || c.B.Action == shortcut.Action)
            .Select(c => c.A.Action == shortcut.Action ? c.B : c.A)
            .DistinctBy(s => s.Action)];
    }

    void Set(Shortcut shortcut, string? keys)
    {
        if (keys is null || Normalize(keys) == Normalize(shortcut.DefaultKeys)) Overrides.Remove(shortcut.Action);
        else Overrides[shortcut.Action] = keys;
        Saved();
    }

    void Saved()
    {
        // NOTE: synchronous like the app's other settings writes (one small file); move AppSettings.Save to the pool for all of them together.
        _save();
        AppShortcuts.NotifyKeysChanged();
        Refresh();
    }

    void Refresh()
    {
        var pairs = AppShortcuts.Conflicts(_all, Overrides).ToList();
        foreach (var row in _rows)
        {
            row.Refresh();
            var others = pairs.Where(p => p.A.Action == row.Action || p.B.Action == row.Action)
                .Select(p => p.A.Action == row.Action ? p.B : p.A).DistinctBy(s => s.Action).ToList();
            row.Conflict = others.Count == 0 ? null : "Conflicts with " + string.Join(", ", others.Select(s => $"{s.Action} ({s.Area})")) + ".";
        }
        Conflicts = [.. pairs.Select(p => $"{p.Chord}: {p.A.Action} ({p.A.Area}) and {p.B.Action} ({p.B.Area})")];
        HasOverrides = _rows.Any(r => r.IsOverridden);
        ApplyFilter();
    }

    void ApplyFilter()
    {
        var text = Filter.Trim();
        bool Matches(KeyboardShortcutRow r) => text.Length == 0
            || r.Action.Contains(text, StringComparison.OrdinalIgnoreCase) || r.Shortcut.Area.Contains(text, StringComparison.OrdinalIgnoreCase)
            || r.Keys.Contains(text, StringComparison.OrdinalIgnoreCase)
            || r.Keys.Replace("Ctrl+", "Cmd+", StringComparison.Ordinal).Contains(text, StringComparison.OrdinalIgnoreCase);
        Groups = [.. _rows.Where(Matches).GroupBy(r => r.Shortcut.Area).Select(g => new KeyboardShortcutGroup(g.Key, [.. g]))];
    }

    static string Normalize(string keys) => string.Join(", ", AppShortcuts.Chords(keys));

    /// <summary>A key that types (letter, digit, punctuation, Space, Tab) without Ctrl or Alt would fire while editing text.</summary>
    static bool TypesText(string chord)
    {
        var plus = chord.Length > 1 ? chord.LastIndexOf('+', chord.Length - 2) : -1;
        var (mods, key) = plus < 0 ? ("", chord) : (chord[..plus], chord[(plus + 1)..]);
        var modifiers = mods.Split('+');
        return !modifiers.Contains("Ctrl") && !modifiers.Contains("Alt") && (key.Length == 1 || key is "Space" or "Tab" or "Backspace");
    }
}

/// <summary>One shortcut in the Keyboard preferences list.</summary>
public sealed partial class KeyboardShortcutRow(KeyboardPreferencesViewModel owner, Shortcut shortcut) : ObservableObject
{
    public Shortcut Shortcut => shortcut;
    public string Action => shortcut.Action;
    public bool CanRebind => !shortcut.Fixed;
    public string Keys => AppShortcuts.KeysOf(shortcut, owner.Overrides);
    public bool IsOverridden => AppShortcuts.IsOverridden(shortcut, owner.Overrides);
    public string ResetTip => $"Reset to {shortcut.DefaultKeys}";
    public string RecordTip => CanRebind ? "Record new keys (Esc cancels)" : "Built in: handled by the control or a key pattern, so it can't be rebound";

    /// <summary>What the keycap shows: a prompt while recording, a clashing chord waiting for "Use anyway", else the keys.</summary>
    public string ShownKeys => IsRecording ? "Press keys…" : Pending ?? Keys;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownKeys))]
    public partial bool IsRecording { get; set; }

    /// <summary>A recorded chord that clashes, not saved until <see cref="UseAnywayCommand"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownKeys), nameof(HasPending))]
    public partial string? Pending { get; set; }

    public bool HasPending => Pending is not null;

    /// <summary>Why the recorded chord isn't saved (clash, plain typing key).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Problem))]
    public partial string? Message { get; set; }

    /// <summary>A clash of the saved keys.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Problem))]
    public partial string? Conflict { get; set; }

    public string? Problem => Message ?? Conflict;

    internal void Refresh()
    {
        OnPropertyChanged(nameof(Keys));
        OnPropertyChanged(nameof(ShownKeys));
        OnPropertyChanged(nameof(IsOverridden));
    }

    internal void Discard() => (Pending, Message) = (null, null);

    [RelayCommand] void Record() => owner.ToggleRecording(this);

    [RelayCommand] void Reset() => owner.Reset(this);

    [RelayCommand] void UseAnyway() => owner.UsePending(this);

    [RelayCommand] void DiscardPending() => Discard();
}
