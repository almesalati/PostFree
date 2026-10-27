using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Server;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Branches and pull requests: list filters and live updates, detail and merge rules, new pull request, branch picker permissions (fakes), and one local round trip on a real repo.</summary>
public sealed class PullRequestTests
{
    const string Me = "me", Ana = "ana";

    static PullRequestDto Pr(int n, string author, string source, string target = "main", PullRequestState state = PullRequestState.Open) =>
        new(Guid.Empty, n, $"PR {n}", null, source, target, author, author == Me ? "Me Myself" : "Ana Lima", state,
            DateTimeOffset.Now.AddHours(-n), DateTimeOffset.Now.AddMinutes(-n));

    static BranchInfo Branch(string name, bool current = false, bool remoteOnly = false, string? upstream = null) =>
        new(name, current, remoteOnly, upstream, 0, 0, null, null, null);

    [Fact]
    public Task List_filters_by_state_and_scope_and_follows_changes_in_place() => Sta.Run(async () =>
    {
        var source = new FakeSource
        {
            Owned = ["main", "mine"],
            Pulls = [Pr(1, Ana, "ana-1"), Pr(2, Me, "mine", "ana-1"), Pr(3, Ana, "ana-2", "mine"), Pr(4, Ana, "old", state: PullRequestState.Merged)],
        };
        var vm = new PullRequestsViewModel(source);
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal([1, 2, 3], vm.Items.Select(r => r.Number)); // open, latest update first
        Assert.Equal("Open 3", vm.OpenLabel);
        Assert.Equal("Merged 1", vm.MergedLabel);
        vm.ScopeIndex = (int)PullRequestScope.Mine;
        Assert.Equal([2], vm.Items.Select(r => r.Number));
        vm.ScopeIndex = (int)PullRequestScope.ReviewRequested; // targets I own: main and "mine"
        Assert.Equal([1, 3], vm.Items.Select(r => r.Number));
        vm.ScopeIndex = 0;
        vm.StateIndex = (int)PullRequestState.Merged;
        Assert.Equal([4], vm.Items.Select(r => r.Number));
        Assert.True(vm.Items[0].IsMerged);

        // A teammate's change arrives through the source: row and open detail update in place.
        vm.StateIndex = 0;
        vm.Selected = vm.Items.Single(r => r.Number == 1);
        var detail = vm.Detail!;
        source.Raise(Pr(1, Ana, "ana-1") with { Title = "Renamed", CommentCount = 2 });
        await Sta.Idle();
        Assert.Equal("Renamed", vm.Items.Single(r => r.Number == 1).Title);
        Assert.Same(detail, vm.Detail);
        Assert.Equal("Renamed", detail.Pr.Title);
        Assert.True(vm.Items.Single(r => r.Number == 1).HasComments);

        source.Raise(Pr(5, Ana, "new"));
        Assert.Contains(vm.Items, r => r.Number == 5);
        vm.Dispose();
    });

    [Fact]
    public Task Only_the_target_owner_merges_a_clean_preview_and_the_author_updates_a_conflicting_branch() => Sta.Run(async () =>
    {
        var source = new FakeSource { IsServer = true, Owned = ["main"], Preview = new(false, false, []) };

        // Owner of main, clean: Merge enabled; squash goes to the server with the chosen options.
        var detail = new PullRequestDetailViewModel(source, Pr(1, Ana, "ana-1"));
        await detail.LoadAsync();
        Assert.Equal("No conflicts: merges cleanly", detail.PreviewText);
        Assert.True(detail.MergeCommand.CanExecute(null));
        Assert.False(detail.CanUpdateBranch); // not the author
        Assert.False(detail.CanDeleteSource); // not my branch
        detail.Strategy = MergeStrategy.Squash;
        detail.DeleteSource = true;
        await detail.MergeCommand.ExecuteAsync(null);
        Assert.Equal(new MergePullRequestRequest(MergeStrategy.Squash, false), source.LastMerge);
        Assert.Equal(PullRequestState.Merged, detail.Pr.State);
        Assert.False(detail.MergeCommand.CanExecute(null));

        // Not the target's owner: disabled, and the tip says who can.
        detail = new PullRequestDetailViewModel(source, Pr(2, Me, "mine", "ana-1"));
        await detail.LoadAsync();
        Assert.False(detail.MergeCommand.CanExecute(null));
        Assert.Equal("Only the owner of ana-1 can merge", detail.MergeTip);
        Assert.True(detail.CloseCommand.CanExecute(null)); // the author may close

        // Conflicts: no merge; the author gets Update branch, which re-checks afterwards.
        source.Preview = new(false, false, ["collections/a/req.json"]);
        detail = new PullRequestDetailViewModel(source, Pr(3, Me, "mine"));
        await detail.LoadAsync();
        Assert.True(detail.HasConflicts);
        Assert.Equal(["collections/a/req.json"], detail.Conflicts);
        Assert.False(detail.MergeCommand.CanExecute(null));
        Assert.True(detail.UpdateBranchCommand.CanExecute(null));
        source.Preview = new(false, true, []);
        await detail.UpdateBranchCommand.ExecuteAsync(null);
        Assert.Equal(3, source.UpdatedBranchOf);
        Assert.True(detail.MergeCommand.CanExecute(null));

        // Comments: added and counted, the box clears.
        detail.NewComment = "Looks good";
        await detail.AddCommentCommand.ExecuteAsync(null);
        Assert.Equal("Looks good", Assert.Single(detail.Comments).Body);
        Assert.Equal("", detail.NewComment);

        // Commits load when their tab is first shown.
        source.Commits = [new("abc1234def", "Change url", "Me", DateTimeOffset.Now)];
        detail.Tab = 1;
        await Sta.Idle();
        Assert.Single(detail.Commits);
    });

    [Fact]
    public Task New_pull_request_takes_the_last_commit_as_title_and_needs_a_published_source_on_the_server() => Sta.Run(async () =>
    {
        var source = new FakeSource
        {
            IsServer = true,
            Current = "feature",
            Branches = [Branch("feature", current: true), Branch("main", upstream: "origin/main")],
            LastCommit = "Add login request",
        };
        var vm = new NewPullRequestViewModel(source);
        await vm.LoadAsync();
        await Sta.Idle();

        Assert.Equal("feature", vm.SourceBranch);
        Assert.Equal("main", vm.TargetBranch);
        Assert.Equal("Add login request", vm.Title);
        Assert.True(vm.NeedsPublish);
        Assert.False(vm.CreateCommand.CanExecute(null));

        source.Branches = [Branch("feature", current: true, upstream: "origin/feature"), Branch("main", upstream: "origin/main")];
        await vm.PublishCommand.ExecuteAsync(null);
        Assert.Equal("feature", source.Published);
        Assert.False(vm.NeedsPublish);

        vm.Title = "My title"; // typed: a source change no longer overwrites it
        vm.Description = "  why  ";
        var closed = false;
        vm.CloseRequested += () => closed = true;
        await vm.CreateCommand.ExecuteAsync(null);
        Assert.True(closed);
        Assert.Equal(new CreatePullRequestRequest("My title", "why", "feature", "main"), source.LastCreate);
        Assert.NotNull(vm.Created);
    });

    [Fact]
    public Task Branch_picker_lets_you_rename_and_delete_only_your_own_branches() => Sta.Run(async () =>
    {
        var source = new FakeSource
        {
            IsServer = true,
            Owned = ["mine", "local-only"],
            Owners = new() { ["ana-1"] = "Ana Lima", ["mine"] = "Me Myself" },
            Branches = [Branch("mine", current: true, upstream: "origin/mine"), Branch("main", upstream: "origin/main"),
                Branch("local-only"), Branch("ana-1", remoteOnly: true, upstream: "origin/ana-1")],
        };
        var picker = new BranchPickerViewModel(source);
        await picker.LoadAsync();

        var rows = picker.Rows.ToDictionary(r => r.Name);
        Assert.Equal(["mine", "main", "local-only", "ana-1"], picker.Rows.Select(r => r.Name));
        Assert.True(rows["mine"].CanRename);
        Assert.False(rows["mine"].CanDelete); // current
        Assert.Equal("Switch to another branch to delete this one", rows["mine"].DeleteTip);
        Assert.False(rows["main"].CanRename);
        Assert.False(rows["main"].CanDelete);
        Assert.False(rows["ana-1"].CanDelete);
        Assert.Equal("Only Ana Lima can delete this branch", rows["ana-1"].DeleteTip);
        Assert.Equal("on server", rows["ana-1"].Detail);
        Assert.True(rows["local-only"].CanDelete);
        Assert.True(rows["local-only"].CanPublish);
        Assert.Equal("not published", rows["local-only"].Detail);
        Assert.False(rows["mine"].ShowPublish);
        Assert.True(rows["ana-1"].CanMerge);

        // main takes pull requests only: merging into it is disabled, with the reason.
        (source.Current, source.Pushable, source.RequirePullRequests) = ("main", ["mine", "local-only"], true);
        picker = new BranchPickerViewModel(source);
        await picker.LoadAsync();
        Assert.False(picker.Rows.Single(r => r.Name == "ana-1").CanMerge);
        Assert.Equal("main takes changes through pull requests only", picker.Rows.Single(r => r.Name == "ana-1").MergeTip);

        // Delete on someone else's branch does nothing; search filters; New branch takes an unmatched search as the name.
        await picker.DeleteCommand.ExecuteAsync(picker.Rows.Single(r => r.Name == "ana-1"));
        Assert.Null(source.Deleted);
        picker.Search = "ANA";
        Assert.Equal(["ana-1"], picker.Rows.Select(r => r.Name));
        picker.Search = "feature/login";
        Assert.Empty(picker.Rows);
        picker.BeginNewCommand.Execute(null);
        Assert.Equal("feature/login", picker.EditName);
        Assert.True(picker.CommitEditCommand.CanExecute(null));
        picker.EditName = "mine"; // exists
        Assert.False(picker.CommitEditCommand.CanExecute(null));
        picker.EditName = "has space";
        Assert.False(picker.CommitEditCommand.CanExecute(null));
        picker.EditName = "feature/login";
        await picker.CommitEditCommand.ExecuteAsync(null);
        Assert.Equal(("feature/login", (string?)null), source.Created);
    });

    /// <summary>Local mode end to end: branch, edit, local pull request, merge: main has the change and the pull request is Merged.</summary>
    [Fact]
    public Task Local_pull_request_merges_a_branch_into_main_on_a_real_repo() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-prs-" + Guid.NewGuid().ToString("N"));
        try
        {
            var model = WorkspaceStore.Create(root, "prs");
            var store = new WorkspaceStore(root);
            var collection = store.CreateCollection(model, "API");
            var created = store.CreateRequest(collection, "Login", RequestKind.Http);
            created.Url = "https://example.com/v1";
            store.Save(created);

            var settings = new AppSettings { GitName = "Me Myself", GitEmail = "me@example.com" };
            var ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
            await ws.AttachGitAsync(new ServerSession(settings));
            var source = new LocalPullRequestSource(ws, settings);
            Assert.Equal("main", ws.CurrentBranch);

            Assert.True(await source.CreateBranchAsync("feature", null));
            Assert.Equal("feature", ws.CurrentBranch);
            var login = ws.Workspace.AllItems().OfType<RequestItem>().Single();
            login.Url = "https://example.com/v2";
            ws.Store.Save(login);
            ws.Changed("Update Login");

            var pr = await source.CreateAsync(new("Use v2", null, "feature", "main"));
            Assert.Equal("me@example.com", pr.AuthorId);
            var detail = new PullRequestDetailViewModel(source, pr);
            await detail.LoadAsync(); // commits the pending edit on feature (preview reads branches)
            Assert.True(detail.Preview is { UpToDate: false, HasConflicts: false }, detail.Error);
            Assert.True(detail.MergeCommand.CanExecute(null), detail.MergeTip);
            detail.Tab = 1;
            await Sta.Idle(100);
            Assert.Contains(detail.Commits, c => c.Message.StartsWith("Update Login", StringComparison.Ordinal));

            await detail.MergeCommand.ExecuteAsync(null);
            Assert.True(detail.Error.Length == 0, detail.Error);
            Assert.Equal(PullRequestState.Merged, detail.Pr.State);
            Assert.Equal("main", ws.CurrentBranch);
            Assert.Equal("https://example.com/v2", ws.Workspace.AllItems().OfType<RequestItem>().Single().Url);
            Assert.Contains("example.com/v2", await File.ReadAllTextAsync(login.Path));
            Assert.Equal(PullRequestState.Merged, new LocalPullRequests(root).Get(pr.Number)!.State);
            Assert.Equal(detail.Pr.MergeSha, await ws.RunGitAsync(g => g.Branches().Single(b => b.Name == "main").TipSha));
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // git object files are read-only
        }
    });

    /// <summary>In-memory source: ownership and branches from the fields, every call recorded.</summary>
    internal sealed class FakeSource : IPullRequestSource
    {
        public bool IsServer { get; set; }
        public string MeId => Me;
        public string Current { get; set; } = "main";
        public string CurrentBranch => Current;
        public bool RequirePullRequests { get; set; }
        public bool CanSquash => IsServer;
        public HashSet<string> Owned { get; set; } = [];
        public HashSet<string>? Pushable { get; set; }
        public Dictionary<string, string> Owners { get; set; } = [];
        public List<PullRequestDto> Pulls { get; set; } = [];
        public List<BranchInfo> Branches { get; set; } = [];
        public MergePreview Preview { get; set; } = new(false, false, []);
        public List<GitCommitInfo> Commits { get; set; } = [];
        public string? LastCommit { get; set; }
        public MergePullRequestRequest? LastMerge { get; private set; }
        public CreatePullRequestRequest? LastCreate { get; private set; }
        public int? UpdatedBranchOf { get; private set; }
        public string? Published { get; private set; }
        public string? Deleted { get; private set; }
        public (string, string?)? Created { get; private set; }
        readonly List<PullRequestCommentDto> _comments = [];

        public event Action<PullRequestDto>? PullRequestChanged;
        public event Action? BranchesChanged;

        public void Raise(PullRequestDto pr)
        {
            Pulls.RemoveAll(p => p.Number == pr.Number);
            Pulls.Add(pr);
            PullRequestChanged?.Invoke(pr);
            BranchesChanged?.Invoke();
        }

        public Task RefreshAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<BranchInfo>> BranchesAsync() => Task.FromResult<IReadOnlyList<BranchInfo>>([.. Branches]);
        public string? OwnerName(string branch) => Owners.GetValueOrDefault(branch);
        public bool Owns(string branch) => Owned.Contains(branch);
        public bool CanPushTo(string branch) => Pushable?.Contains(branch) ?? true;
        public Task<bool> SwitchAsync(string branch) => Task.FromResult(true);
        public Task<bool> CreateBranchAsync(string name, string? from) { Created = (name, from); return Task.FromResult(true); }
        public Task<bool> RenameBranchAsync(BranchInfo branch, string newName) => Task.FromResult(true);
        public Task<bool> DeleteBranchAsync(BranchInfo branch) { Deleted = branch.Name; return Task.FromResult(true); }
        public Task<bool> PublishBranchAsync(string name) { Published = name; return Task.FromResult(true); }
        public Task<bool> MergeIntoCurrentAsync(string source) => Task.FromResult(true);
        public Task<string?> LastCommitMessageAsync(string branch) => Task.FromResult(LastCommit);

        public Task<IReadOnlyList<PullRequestDto>> ListAsync() => Task.FromResult<IReadOnlyList<PullRequestDto>>([.. Pulls]);
        public Task<IReadOnlyList<PullRequestCommentDto>> CommentsAsync(int number) =>
            Task.FromResult<IReadOnlyList<PullRequestCommentDto>>([.. _comments.Where(c => c.Number == number)]);

        public Task<PullRequestDto> CreateAsync(CreatePullRequestRequest request)
        {
            LastCreate = request;
            var pr = Pr(Pulls.Count + 1, Me, request.SourceBranch, request.TargetBranch) with { Title = request.Title, Description = request.Description };
            Raise(pr);
            return Task.FromResult(pr);
        }

        public Task<PullRequestDto> UpdateAsync(int number, UpdatePullRequestRequest request)
        {
            var pr = Pulls.FirstOrDefault(p => p.Number == number) ?? Pr(number, Me, "x");
            pr = pr with { State = request.State ?? pr.State, Title = request.Title ?? pr.Title };
            Raise(pr);
            return Task.FromResult(pr);
        }

        public Task<PullRequestCommentDto> AddCommentAsync(int number, string body)
        {
            var c = new PullRequestCommentDto(Guid.NewGuid(), number, Me, "Me Myself", body, DateTimeOffset.Now);
            _comments.Add(c);
            return Task.FromResult(c);
        }

        public (string From, string To, bool MergeBase) DiffRange(PullRequestDto pr) => (pr.TargetBranch, pr.SourceBranch, true);
        public Task<IReadOnlyList<GitCommitInfo>> CommitsAsync(PullRequestDto pr) => Task.FromResult<IReadOnlyList<GitCommitInfo>>([.. Commits]);
        public ChangesViewModel Changes(PullRequestDto pr) =>
            new("changes", new ChangeSource(() => Task.FromResult<IReadOnlyList<FileChange>>([]), _ => Task.FromResult<(string?, string?)>((null, null))));
        public Task<MergePreview> PreviewAsync(PullRequestDto pr) => Task.FromResult(Preview);

        public Task<PullRequestDto?> MergeAsync(PullRequestDto pr, MergePullRequestRequest options)
        {
            LastMerge = options;
            var merged = pr with { State = PullRequestState.Merged, MergedById = Me, MergedByName = "Me Myself", MergedAt = DateTimeOffset.Now, MergeSha = "abc" };
            Raise(merged);
            return Task.FromResult<PullRequestDto?>(merged);
        }

        public Task<bool> UpdateBranchAsync(PullRequestDto pr)
        {
            UpdatedBranchOf = pr.Number;
            return Task.FromResult(true);
        }
    }
}
