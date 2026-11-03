using Avalonia.Input;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Rebindable shortcuts: keys text ↔ gestures, override lookup, conflicts, the Keyboard preferences view-model, live bindings.</summary>
[Collection(nameof(SmokeTests))] // shares the static AppSettings.Current / KeysChanged with the window tests
public sealed class KeyboardShortcutsTests
{
    [Fact]
    public void Every_rebindable_default_parses_and_formats_back()
    {
        foreach (var s in AppShortcuts.All.Where(s => !s.Fixed))
        {
            var gestures = ShortcutKeys.Parse(s.DefaultKeys);
            Assert.True(gestures is not null, $"{s.Area} / {s.Action}: \"{s.DefaultKeys}\" doesn't parse");
            Assert.Equal(string.Join(", ", AppShortcuts.Chords(s.DefaultKeys)), string.Join(", ", gestures.Select(g => ShortcutKeys.Format(g.Key, g.KeyModifiers))));
        }
    }

    [Theory]
    [InlineData("Ctrl+1…9")]
    [InlineData("Alt+Up / Alt+Down")]
    [InlineData("A-Z")]
    [InlineData("Hyper+K")]
    [InlineData("Ctrl+Nope")]
    public void Parse_rejects_patterns_and_unknown_names(string keys) => Assert.Null(ShortcutKeys.Parse(keys));

    [Fact]
    public void Format_writes_chords_in_table_order_and_waits_on_lone_modifiers()
    {
        var ctrl = ShortcutKeys.CommandModifier;
        Assert.Equal("Ctrl+Shift+K", ShortcutKeys.Format(Key.K, KeyModifiers.Shift | ctrl));
        Assert.Equal("Ctrl+,", ShortcutKeys.Format(Key.OemComma, ctrl));
        Assert.Equal("Alt+1", ShortcutKeys.Format(Key.D1, KeyModifiers.Alt));
        Assert.Equal("Del", ShortcutKeys.Format(Key.Delete, KeyModifiers.None));
        Assert.Null(ShortcutKeys.Format(Key.LeftCtrl, ctrl));
        Assert.Equal(["Ctrl+Shift+Alt+K", "Esc", "Ctrl+Alt+1", "Ctrl+Alt+2"], AppShortcuts.Chords("Alt+Shift+Ctrl+k, Escape, Ctrl+Alt+1…2"));
    }

    [Fact]
    public void KeysOf_takes_the_override_except_for_fixed_shortcuts()
    {
        Dictionary<string, string> overrides = new()
        {
            [AppShortcuts.SaveRequest.Action] = "Ctrl+Shift+K",
            [AppShortcuts.GoToTab.Action] = "Ctrl+K",
        };

        Assert.Equal("Ctrl+Shift+K", AppShortcuts.KeysOf(AppShortcuts.SaveRequest, overrides));
        Assert.Equal("Ctrl+S", AppShortcuts.KeysOf(AppShortcuts.Save, overrides));
        Assert.Equal("Ctrl+1…9", AppShortcuts.KeysOf(AppShortcuts.GoToTab, overrides));
    }

    [Fact]
    public void Conflicts_cover_same_area_and_window_level_but_not_the_defaults()
    {
        var all = AppShortcuts.All.ToList();
        Assert.Empty(AppShortcuts.Conflicts(all, new Dictionary<string, string>()));

        // Request-scoped vs window-level Sync.
        var withSync = AppShortcuts.Conflicts(all, new Dictionary<string, string> { [AppShortcuts.SaveRequest.Action] = "Ctrl+Shift+S" }).ToList();
        Assert.Contains(withSync, c => c.A == AppShortcuts.Sync || c.B == AppShortcuts.Sync);
        // Same area.
        Assert.Single(AppShortcuts.Conflicts(all, new Dictionary<string, string> { [AppShortcuts.SidebarRename.Action] = "Ctrl+D" }));
        // Response vs sidebar never fire together.
        Assert.Empty(AppShortcuts.Conflicts(all, new Dictionary<string, string> { [AppShortcuts.ResponseFind.Action] = "Ctrl+D" }));
    }

    [Fact]
    public void Recording_saves_clean_chords_and_holds_clashing_ones_until_confirmed()
    {
        var settings = new AppSettings();
        var saves = 0;
        var vm = new KeyboardPreferencesViewModel(settings, () => saves++);
        var rows = vm.Groups.SelectMany(g => g.Rows).ToList();
        var save = rows.Single(r => r.Shortcut == AppShortcuts.SaveRequest);
        var overrides = settings.Preferences.KeyOverrides;

        save.RecordCommand.Execute(null);
        vm.Capture("K"); // a typing key: refused, still recording
        Assert.Same(save, vm.Recording);
        Assert.NotNull(save.Message);

        vm.Capture("Ctrl+Shift+K");
        Assert.Null(vm.Recording);
        Assert.Equal("Ctrl+Shift+K", overrides[AppShortcuts.SaveRequest.Action]);
        Assert.True(save.IsOverridden);
        Assert.Equal(1, saves);

        save.RecordCommand.Execute(null);
        vm.Capture("Ctrl+Shift+S"); // Sync
        Assert.Equal("Ctrl+Shift+S", save.Pending);
        Assert.Equal("Ctrl+Shift+K", overrides[AppShortcuts.SaveRequest.Action]);
        Assert.False(vm.HasConflicts);

        save.UseAnywayCommand.Execute(null);
        Assert.Equal("Ctrl+Shift+S", overrides[AppShortcuts.SaveRequest.Action]);
        Assert.True(vm.HasConflicts);
        Assert.NotNull(save.Conflict);

        save.ResetCommand.Execute(null);
        Assert.Empty(overrides);
        Assert.False(vm.HasConflicts);
        Assert.False(vm.HasOverrides);

        rows.First(r => !r.CanRebind).RecordCommand.Execute(null); // fixed: never records
        Assert.Null(vm.Recording);
    }

    [Fact]
    public Task Keyboard_view_records_the_next_chord() => Sta.Run(async () =>
    {
        var settings = new AppSettings();
        var vm = new KeyboardPreferencesViewModel(settings, () => { });
        var view = new KeyboardPreferencesView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Content = view, Width = 700, Height = 500 };
        window.Show();
        await Sta.Idle();

        var row = vm.Groups.SelectMany(g => g.Rows).Single(r => r.Shortcut == AppShortcuts.CopyAsCurl);
        row.RecordCommand.Execute(null);
        view.RaiseEvent(new KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Key.LeftShift, KeyModifiers = KeyModifiers.Shift });
        Assert.Same(row, vm.Recording); // a lone modifier keeps waiting
        view.RaiseEvent(new KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Key.J, KeyModifiers = KeyModifiers.Shift | ShortcutKeys.CommandModifier });

        Assert.Null(vm.Recording);
        Assert.Equal("Ctrl+Shift+J", settings.Preferences.KeyOverrides[AppShortcuts.CopyAsCurl.Action]);
        window.Close();
    });

    [Fact]
    public Task Bound_gestures_follow_a_rebind_live() => Sta.Run(async () =>
    {
        var previous = AppSettings.Current;
        AppSettings.Current = new AppSettings();
        try
        {
            var view = new RequestView();
            var binding = new KeyBinding();
            ShortcutKeys.Bind(binding, AppShortcuts.SaveRequest);
            await Sta.Idle();
            var ctrl = ShortcutKeys.CommandModifier;
            Assert.Equal(new KeyGesture(Key.S, ctrl), binding.Gesture);
            Assert.Contains(view.KeyBindings, b => Equals(b.Gesture, new KeyGesture(Key.S, ctrl)));

            AppSettings.Current.Preferences.KeyOverrides[AppShortcuts.SaveRequest.Action] = "Ctrl+Shift+K";
            AppShortcuts.NotifyKeysChanged();
            await Sta.Idle();

            Assert.Equal(new KeyGesture(Key.K, ctrl | KeyModifiers.Shift), binding.Gesture);
            Assert.Contains(view.KeyBindings, b => Equals(b.Gesture, new KeyGesture(Key.K, ctrl | KeyModifiers.Shift)));
            Assert.DoesNotContain(view.KeyBindings, b => Equals(b.Gesture, new KeyGesture(Key.S, ctrl)));
        }
        finally
        {
            AppSettings.Current = previous;
            AppShortcuts.NotifyKeysChanged();
        }
    });
    [Fact]
    public Task Ctrl_PageDown_and_PageUp_step_through_tabs_in_order_and_wrap() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-steptab-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = PostFree.Core.Storage.WorkspaceStore.Create(root, "Tabs");
            var store = new PostFree.Core.Storage.WorkspaceStore(root);
            var col = store.CreateCollection(created, "C");
            foreach (var name in new[] { "A", "B", "C" }) store.CreateRequest(col, name);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            foreach (var r in ws.Workspace.AllItems().OfType<PostFree.Core.Model.RequestItem>()) ws.Open(r);
            var tabs = ws.Tabs.ToList();
            ws.SelectedTab = tabs[^1];

            vm.StepTabCommand.Execute(1);
            Assert.Same(tabs[0], ws.SelectedTab);
            vm.StepTabCommand.Execute(-1);
            Assert.Same(tabs[^1], ws.SelectedTab);
            vm.StepTabCommand.Execute(-1);
            Assert.Same(tabs[^2], ws.SelectedTab);
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    });
}
