using System.Text.Json;
using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Diff view-model (rows, folds, inline, navigation, field mode), the changes browser, blame and the merge editor, on fake data.</summary>
[Collection(nameof(SmokeTests))] // the inline toggle writes the static AppSettings.Current
public sealed class DiffViewTests
{
    static string Text(IEnumerable<string> lines) => string.Join("\n", lines) + "\n";

    static string[] Numbered(int count) => [.. Enumerable.Range(1, count).Select(i => $"line {i}")];

    [Fact]
    public void Text_rows_fold_unchanged_runs_to_the_context_around_each_change()
    {
        var old = Numbered(40);
        var @new = (string[])old.Clone();
        @new[19] = "line 20 edited";

        var vm = DiffViewModel.Build(Text(old), Text(@new));

        Assert.Equal("1 line changed", vm.Summary);
        Assert.False(vm.CanShowFields);
        // 16 hidden, 3 context, the change, 3 context, 17 hidden.
        Assert.Equal(new DiffFold(0, 16, 0), vm.Rows[0]);
        var change = Assert.IsType<DiffTextRow>(vm.Rows[4]);
        Assert.Equal((DiffKind.Changed, 20, 20, "line 20", "line 20 edited"), (change.Kind, change.LeftNo, change.RightNo, change.Left, change.Right));
        Assert.Equal([new(7, 7)], change.RightWords); // " edited"
        Assert.Equal(new DiffFold(23, 17, 0), vm.Rows[^1]);
        Assert.Equal(9, vm.Rows.Count);

        vm.ExpandCommand.Execute(vm.Rows[0]);
        Assert.Equal(24, vm.Rows.Count);
        Assert.Equal((1, 1, "line 1"), vm.Rows[0] is DiffTextRow { Kind: DiffKind.Same } r ? (r.LeftNo, r.RightNo, r.Left) : default);
    }

    [Fact]
    public void Identical_texts_show_in_full_and_inline_splits_a_modified_pair_into_removed_then_added()
    {
        Assert.Equal(3, DiffViewModel.Build("a\nb\nc\n", "a\nb\nc\n").Rows.Count);
        Assert.Equal("No differences", DiffViewModel.Build("a\n", "a\n").Summary);

        var vm = DiffViewModel.Build("a\nold value\nc\n", "a\nnew value\nadded\nc\n");
        vm.Inline = true;
        if (AppSettings.Current is { } settings) settings.DiffInline = false; // shared settings: leave the default for other tests
        var rows = vm.Rows.Cast<DiffTextRow>().ToList();
        Assert.Equal([DiffKind.Same, DiffKind.Removed, DiffKind.Added, DiffKind.Added, DiffKind.Same], rows.Select(r => r.Kind));
        Assert.Equal(["", "−", "+", "+", ""], rows.Select(r => r.Sign));
        Assert.Equal([new(0, 3)], rows[1].TextWords); // "old"
        Assert.Equal([new(0, 3)], rows[2].TextWords); // "new"
        Assert.Empty(rows[3].TextWords); // a pure add has no partner
        Assert.Equal((3, "added"), (rows[3].RightNo!.Value, rows[3].Text));
    }

    [Fact]
    public void Next_and_previous_change_walk_the_change_blocks()
    {
        var old = Numbered(60);
        var @new = old.ToList();
        @new[9] = "ten";
        @new.Insert(40, "inserted");
        @new.Insert(41, "inserted too");
        var vm = DiffViewModel.Build(Text(old), Text(@new));

        vm.NextChangeCommand.Execute(null);
        var first = vm.CurrentIndex;
        Assert.Equal("ten", ((DiffTextRow)vm.Rows[first]).Right);
        vm.NextChangeCommand.Execute(null);
        Assert.Equal("inserted", ((DiffTextRow)vm.Rows[vm.CurrentIndex]).Right);
        var second = vm.CurrentIndex;
        vm.NextChangeCommand.Execute(null); // no third change: stays
        Assert.Equal(second, vm.CurrentIndex);
        vm.PreviousChangeCommand.Execute(null);
        Assert.Equal(first, vm.CurrentIndex);
    }

    static string RequestJson(Action<RequestItem> edit)
    {
        var r = new RequestItem { Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), Name = "Get user", Url = "https://api/users/1" };
        r.Headers.Add(new KeyValue { Key = "Accept", Value = "application/json" });
        r.Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "secret-1" } };
        edit(r);
        return JsonSerializer.Serialize(r, WorkspaceStore.Json) + "\n";
    }

    [Fact]
    public void Field_mode_groups_item_changes_and_never_shows_secret_values()
    {
        var old = RequestJson(_ => { });
        var @new = RequestJson(r =>
        {
            r.Url = "https://api/users/2";
            r.Headers[0].Value = "text/plain";
            r.Headers.Add(new KeyValue { Key = "X-Trace", Value = "on" });
            r.Auth.Values[AuthKeys.Token] = "secret-2";
        });

        var vm = DiffViewModel.Build(old, @new, "users/get-user.req.json");

        Assert.True(vm.CanShowFields);
        Assert.True(vm.ShowFields); // the default for item files
        var groups = vm.Fields.OfType<FieldGroup>().Select(g => g.Name).ToList();
        Assert.Equal(["Auth", "Headers"], groups);
        var rows = vm.Fields.OfType<FieldRow>().ToList();
        Assert.Equal("https://api/users/2", rows.Single(r => r.Field == "URL").New); // a lone field: its own row, no group
        var accept = rows.Single(r => r.Field == "Accept");
        Assert.Equal(("application/json", "text/plain", true), (accept.Old, accept.New, accept.HasOld));
        Assert.Equal("added", rows.Single(r => r.Field == "X-Trace").KindText);
        var token = rows.Single(r => r.Masked);
        Assert.False(token.HasOld || token.HasNew);
        Assert.Equal("changed, hidden", token.KindText);
        Assert.DoesNotContain(rows, r => r.Old?.Contains("secret") == true || r.New?.Contains("secret") == true);

        // Not an item file, or not JSON: the text diff only.
        Assert.False(DiffViewModel.Build("{", "{}", "users/get-user.req.json").CanShowFields);
        vm.NextChangeCommand.Execute(null);
        Assert.False(vm.ShowFields); // navigating switches to the text rows
    }

    [Fact]
    public Task Changes_browser_lists_files_by_item_name_and_diffs_the_selection() => Sta.Run(async () =>
    {
        FileChange[] changes =
        [
            new("users/get-user.req.json", null, FileChangeKind.Modified),
            new("users/folder.json", null, FileChangeKind.Added),
            new("environments/dev.env.json", null, FileChangeKind.Deleted),
            new("orders/list.req.json", "old/list.req.json", FileChangeKind.Renamed),
        ];
        var source = new ChangeSource(() => Task.FromResult<IReadOnlyList<FileChange>>(changes),
            c => Task.FromResult<(string?, string?)>(c.Kind == FileChangeKind.Added ? (null, "{}\n") : ("a\n", "b\n")));
        var vm = new ChangesViewModel("Test", source, path => path == "users/get-user.req.json" ? "Get user" : null, select: "users/folder.json");

        await vm.LoadAsync();
        for (var i = 0; i < 50 && vm.Diff is null; i++) await Sta.Idle(10);

        Assert.Equal(["Get user", "users", "dev", "list"], vm.Files.Select(f => f.Name));
        Assert.Equal(["users", "", "environments", "orders"], vm.Files.Select(f => f.Location));
        Assert.Equal(["DocumentEdit", "DocumentAdd", "DocumentDismiss", "DocumentArrowRight"], vm.Files.Select(f => f.Icon));
        Assert.Equal("4 changed files", vm.Status);
        Assert.Equal("users/folder.json", vm.SelectedFile!.Change.Path);
        Assert.Equal("New file.", vm.Diff!.Notice);
    });

    [Fact]
    public void Blame_tints_by_commit_and_finds_who_changed_each_field_last()
    {
        var text = "{\n  \"name\": \"Get user\",\n  \"url\": \"https://api\",\n  \"headers\": [\n    {}\n  ]\n}\n";
        var old = DateTimeOffset.Now.AddDays(-3);
        BlameHunk a = new(1, 2, "aaa", "Ann", "ann@x", old, "Create"), b = new(3, 1, "bbb", "Bob", "bob@x", old.AddDays(1), "Point at prod"),
            c = new(4, 4, "aaa", "Ann", "ann@x", old, "Create");

        var (lines, fields) = BlameViewModel.Build(text, [a, b, c]);

        Assert.Equal(7, lines.Count);
        Assert.Equal([0, 0, 1, 0, 0, 0, 0], lines.Select(l => l.Tint));
        Assert.Equal([true, false, true, true, false, false, false], lines.Select(l => l.IsFirst));
        Assert.Equal(("Bob", "Point at prod"), (lines[2].Author, lines[2].Summary));
        Assert.Equal("", lines[1].Author); // gutter text on a hunk's first line only
        Assert.Equal([("Name", "Ann"), ("URL", "Bob"), ("Headers", "Ann")], fields.Select(f => (f.Field, f.Author)));
    }

    [Fact]
    public async Task Merge_editor_composes_from_hunk_choices_and_validates_json_before_saving()
    {
        var mine = "{\n  \"name\": \"Mine\",\n  \"url\": \"a\",\n  \"seq\": 1\n}\n";
        var theirs = "{\n  \"name\": \"Theirs\",\n  \"url\": \"a\",\n  \"seq\": 2\n}\n";
        string? saved = null;
        var vm = new MergeViewModel("users/x.req.json", mine, theirs, merged => { saved = merged; return Task.CompletedTask; });

        Assert.Equal(2, vm.Hunks.Count);
        Assert.Equal(mine, vm.Result); // unresolved hunks keep my lines
        Assert.Equal(2, vm.Diff.Rows.OfType<DiffHunkRow>().Count());

        vm.Hunks[0].AcceptTheirsCommand.Execute(null);
        vm.Hunks[1].AcceptBothCommand.Execute(null);
        Assert.Equal("{\n  \"name\": \"Theirs\",\n  \"url\": \"a\",\n  \"seq\": 1\n  \"seq\": 2\n}\n", vm.Result);

        // Invalid JSON is refused with the parser's message.
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(saved);
        Assert.Contains("valid JSON", vm.Error);

        // A hand edit turns the hunk buttons off until Reset.
        vm.Result = theirs;
        Assert.True(vm.IsEdited);
        Assert.False(vm.Hunks[0].CanChoose);
        vm.Hunks[0].AcceptMineCommand.Execute(null);
        Assert.Equal(theirs, vm.Result);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(theirs, saved);
        Assert.True(vm.Saved);

        vm.ResetCommand.Execute(null);
        Assert.False(vm.IsEdited);
        Assert.True(vm.Hunks[0].CanChoose);
    }
}
