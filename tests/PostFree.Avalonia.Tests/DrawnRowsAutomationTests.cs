using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using PostFree.Core.Git;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>The drawn row lists (changed files, diff lines) show their rows in view to screen readers as selectable, focusable list items.</summary>
[Collection(nameof(SmokeTests))] // DiffViewModel reads the static AppSettings.Current
public sealed class DrawnRowsAutomationTests
{
    /// <summary>The automation tree from the window down to the list named <paramref name="name"/>.</summary>
    static AutomationPeer FindList(Window window, string name)
    {
        var stack = new Stack<AutomationPeer>([ControlAutomationPeer.CreatePeerForElement(window)]);
        while (stack.TryPop(out var peer))
        {
            if (peer.GetAutomationControlType() == AutomationControlType.List && peer.GetName() == name) return peer;
            foreach (var child in peer.GetChildren()) stack.Push(child);
        }
        throw new InvalidOperationException($"no list '{name}' in the automation tree");
    }

    [Fact]
    public Task Changed_files_are_named_selectable_focusable_list_items() => Sta.Run(async () =>
    {
        ChangedFile[] files = [.. Enumerable.Range(0, 200).Select(i =>
            new ChangedFile(new FileChange($"c/r{i}.json", null, i % 2 == 0 ? FileChangeKind.Added : FileChangeKind.Modified), $"Request {i}", "Collection"))];
        var list = new ChangedFileList { Items = files, [Avalonia.Automation.AutomationProperties.NameProperty] = "Changed files" };
        var window = new Window { Width = 400, Height = 300, Content = new ScrollViewer { Content = list } };
        window.Show();
        await Sta.Idle();

        var peer = FindList(window, "Changed files");
        var rows = peer.GetChildren();
        Assert.InRange(rows.Count, 5, 30); // only the rows in view
        Assert.All(rows, r => Assert.Equal(AutomationControlType.ListItem, r.GetAutomationControlType()));
        Assert.Equal("Request 0, Added, Collection", rows[0].GetName());
        Assert.Equal("Request 1, Modified, Collection", rows[1].GetName());
        Assert.True(rows[1].GetBoundingRectangle().Top > rows[0].GetBoundingRectangle().Top);

        // Select from automation; focus lands on the selected row; the keyboard moves both.
        rows[2].GetProvider<ISelectionItemProvider>()!.Select();
        Assert.Same(files[2], list.SelectedItem);
        Assert.True(rows[2].GetProvider<ISelectionItemProvider>()!.IsSelected);
        Assert.Same(rows[2], Assert.Single(peer.GetProvider<ISelectionProvider>()!.GetSelection()));
        rows[3].SetFocus();
        Assert.True(list.IsFocused);
        Assert.True(rows[3].HasKeyboardFocus());
        Assert.False(rows[2].HasKeyboardFocus());
        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        Assert.Same(files[4], list.SelectedItem);
        Assert.True(rows[4].HasKeyboardFocus());

        // End scrolls to the last file: the items become the rows now in view.
        window.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.None);
        await Sta.Idle();
        var last = peer.GetChildren()[^1];
        Assert.Equal("Request 199, Modified, Collection", last.GetName());
        Assert.True(last.HasKeyboardFocus());
        window.Close();
    });

    [Fact]
    public Task Runner_results_append_in_view_and_are_named_list_items() => Sta.Run(async () =>
    {
        var results = new System.Collections.ObjectModel.ObservableCollection<RunRow>();
        var list = new RunResultList { Items = results, [Avalonia.Automation.AutomationProperties.NameProperty] = "Results" };
        var window = new Window { Width = 900, Height = 300, Content = new ScrollViewer { Content = list } };
        window.Show();
        await Sta.Idle();
        var peer = FindList(window, "Results");
        Assert.Empty(peer.GetChildren());

        for (var i = 0; i < 100; i++) results.Add(new RunRow(1, "GET", $"Request {i}", 200, "200 OK", "3 ms", 1, i == 1 ? 1 : 0, i == 1 ? "boom" : null));
        await Sta.Idle();
        var rows = peer.GetChildren();
        Assert.InRange(rows.Count, 5, 30); // only the rows in view
        Assert.Equal("1, GET Request 0, 200 OK, 3 ms, 1 passed, 0 failed", rows[0].GetName());
        Assert.Equal("1, GET Request 1, 200 OK, 3 ms, 1 passed, 1 failed, boom", rows[1].GetName());
        Assert.Equal(100 * rows[0].GetBoundingRectangle().Height, list.Bounds.Height, 3); // the extent covers every row

        window.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.None); // not focused yet: nothing moves
        rows[0].SetFocus();
        window.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.None);
        await Sta.Idle();
        Assert.Equal("1, GET Request 99, 200 OK, 3 ms, 1 passed, 0 failed", peer.GetChildren()[^1].GetName());
        Assert.True(peer.GetChildren()[^1].HasKeyboardFocus());

        results.Clear(); // the next run
        await Sta.Idle();
        Assert.Empty(peer.GetChildren());
        Assert.Equal(-1, list.SelectedRow);
        window.Close();
    });

    [Fact]
    public Task Diff_lines_name_number_kind_and_text_and_move_with_the_keyboard() => Sta.Run(async () =>
    {
        var vm = DiffViewModel.Build("a\nold value\nc\n", "a\nnew value\nadded\nc\n");
        var view = new DiffView { DataContext = vm };
        var window = new Window { Width = 800, Height = 400, Content = view };
        window.Show();
        await Sta.Idle();

        var peer = FindList(window, "Diff lines");
        Assert.Equal(["Line 1 unchanged: a", "Line 2 removed: old value; line 2 added: new value", "Line 3 added: added", "Line 4 unchanged: c"],
            peer.GetChildren().Select(r => r.GetName()));
        var lines = (DiffLines)((ControlAutomationPeer)peer).Owner;

        peer.GetChildren()[1].SetFocus();
        Assert.True(lines.IsFocused);
        Assert.True(peer.GetChildren()[1].HasKeyboardFocus());
        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        Assert.True(peer.GetChildren()[2].GetProvider<ISelectionItemProvider>()!.IsSelected);
        Assert.True(peer.GetChildren()[2].HasKeyboardFocus());

        vm.Inline = true;
        if (AppSettings.Current is { } settings) settings.DiffInline = false; // shared settings: leave the default for other tests
        await Sta.Idle();
        Assert.Equal("Line 2 removed: old value", peer.GetChildren()[1].GetName());
        Assert.Equal("Line 2 added: new value", peer.GetChildren()[2].GetName());
        window.Close();
    });
}
