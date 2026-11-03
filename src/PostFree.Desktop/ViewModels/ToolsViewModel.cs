using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Tools;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The Tools window (Tools > Developer tools): every <see cref="ToolCatalog"/> tool, searchable, favorites first. The selected
/// tool runs as you type (debounced, on the pool, the stale run cancelled), or on Run for slow and network tools. A paste is
/// recognized (<see cref="ToolCatalog.Detect"/>) and the matching tools are offered. Recipe mode chains tools. Favorites,
/// recipes and recent inputs live in the app settings, never in a workspace. Inputs of Crypto and Security tools are never kept.
/// </summary>
public sealed partial class ToolsViewModel : ObservableObject
{
    const int HistoryPerTool = 10, MaxHistoryInput = 4 * 1024;

    readonly AppSettings _settings;

    public ToolsViewModel(AppSettings settings)
    {
        _settings = settings;
        var favorites = settings.ToolFavorites.ToHashSet(StringComparer.Ordinal);
        Tools = [.. ToolCatalog.All.Select(t => new ToolItem(t) { IsFavorite = favorites.Contains(t.Id) })];
        Categories = [new CategoryChip("All", "Grid", this) { IsSelected = true },
            .. ToolCatalog.Categories.Where(c => Tools.Any(t => t.Category == c.Name)).Select(c => new CategoryChip(c.Name, c.Icon, this))];
        Recipes = [.. settings.ToolRecipes];
        Recipe = new RecipeViewModel(this);
        Selected = Tools.FirstOrDefault(t => t.Tool.Id == settings.LastTool) ?? Filtered.FirstOrDefault();
        CategoryCards = [.. Categories.Skip(1).Select(c => new ToolCategoryCard(c.Name, c.Icon, [.. Tools.Where(t => t.Category == c.Name)]))];
        Mode = HomeMode; // the last tool is ready one click away (the Tool tab)
    }

    // ---- Home ----

    /// <summary>One card per category: its tools' count and first names.</summary>
    public IReadOnlyList<ToolCategoryCard> CategoryCards { get; }
    public IReadOnlyList<ToolItem> PinnedItems => [.. Tools.Where(t => t.IsFavorite)];
    public IReadOnlyList<ToolItem> RecentItems => [.. _settings.RecentTools.Select(id => Tools.FirstOrDefault(t => t.Tool.Id == id)).OfType<ToolItem>()];
    public int ToolCount => Tools.Count;

    /// <summary>A tool from the home page: opened on the Tool tab (also when it is the selected one already).</summary>
    [RelayCommand]
    void OpenTool(ToolItem? item)
    {
        if (item is null) return;
        Selected = item;
        Mode = ToolMode;
    }

    /// <summary>A category card: the list shows that category, its first tool opens.</summary>
    [RelayCommand]
    void OpenCategory(ToolCategoryCard? card)
    {
        if (card is null) return;
        Search = "";
        Category = card.Name;
        OpenTool(card.Tools.FirstOrDefault());
    }

    public string Title => "Developer tools";
    public IReadOnlyList<ToolItem> Tools { get; }
    /// <summary>The category strip above the list ("All" first).</summary>
    public IReadOnlyList<CategoryChip> Categories { get; }
    /// <summary>The category the list shows; null for all.</summary>
    [ObservableProperty] public partial string? Category { get; set; }
    partial void OnCategoryChanged(string? value)
    {
        foreach (var c in Categories) c.IsSelected = c.Name == (value ?? "All");
        OnPropertyChanged(nameof(Filtered));
    }
    public ObservableCollection<ToolRecipe> Recipes { get; }
    public RecipeViewModel Recipe { get; }

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial ToolItem? Selected { get; set; }
    [ObservableProperty] public partial ToolSession? Session { get; private set; }
    /// <summary>Tab: <see cref="HomeMode"/> (categories, pinned and recent tools), <see cref="ToolMode"/> or <see cref="RecipeMode"/>.</summary>
    [ObservableProperty] public partial int Mode { get; set; }
    public const int HomeMode = 0, ToolMode = 1, RecipeMode = 2;

    /// <summary>Favorites first, then catalog order; every search word must match the name, category, keywords or description.</summary>
    public IReadOnlyList<ToolItem> Filtered
    {
        get
        {
            var words = Search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return [.. Tools.Where(t => (Category is null || t.Category == Category) && words.All(t.Matches)).OrderBy(t => t.IsFavorite ? 0 : 1)];
        }
    }

    partial void OnSearchChanged(string value) => OnPropertyChanged(nameof(Filtered));

    partial void OnSelectedChanged(ToolItem? oldValue, ToolItem? newValue)
    {
        var input = Session?.Input ?? "";
        if (Session is { } previous) Remember(previous);
        Session = newValue is null ? null : new ToolSession(newValue.Tool, this, input);
        if (newValue is null) return;
        Use(_settings, newValue.Tool.Id);
        Mode = ToolMode;
        OnPropertyChanged(nameof(RecentItems));
    }

    /// <summary>Raised after a tool is used (the sidebar refreshes its Recent group).</summary>
    public static event Action? Used;

    /// <summary>Remembers <paramref name="id"/> as the last tool and first of the recent ones (six kept).</summary>
    public static void Use(AppSettings settings, string id)
    {
        settings.LastTool = id;
        settings.RecentTools.Remove(id);
        settings.RecentTools.Insert(0, id);
        if (settings.RecentTools.Count > 6) settings.RecentTools.RemoveRange(6, settings.RecentTools.Count - 6);
        Used?.Invoke();
    }

    /// <summary>"Open in Tools" with text: the best matching tool, else the current one.</summary>
    public void OpenWith(string text)
    {
        Mode = ToolMode;
        if (ToolCatalog.Detect(Tools.Select(t => t.Tool), text, 1) is [var best] && Tools.FirstOrDefault(t => t.Tool == best) is { } item)
        {
            Search = "";
            Selected = item;
        }
        if (Session is { } s) s.Input = text;
    }

    [RelayCommand]
    void UseSuggestion(DevTool? tool)
    {
        if (tool is not null && Tools.FirstOrDefault(t => t.Tool == tool) is { } item) Selected = item;
    }

    [RelayCommand]
    void ToggleFavorite(ToolItem? item)
    {
        if ((item ?? Selected) is not { } t) return;
        t.IsFavorite = !t.IsFavorite;
        _settings.ToolFavorites.RemoveAll(id => id == t.Tool.Id);
        if (t.IsFavorite) _settings.ToolFavorites.Add(t.Tool.Id);
        _settings.Save();
        OnPropertyChanged(nameof(Filtered));
        OnPropertyChanged(nameof(PinnedItems));
    }

    /// <summary>The current tool with its options as the recipe's next step.</summary>
    [RelayCommand]
    void AddToRecipe()
    {
        if (Session is not { Tool.Chainable: true } s) return;
        if (Recipe.Steps.Count == 0) Recipe.Input = s.Input;
        Recipe.Add(s.Tool, s.Args());
        Mode = RecipeMode;
    }

    // ---- Recipes ----

    [RelayCommand]
    async Task SaveRecipe()
    {
        if (Recipe.Steps.Count == 0) return;
        if (await Ui.InputAsync("Save recipe", "Name of the recipe.", "Recipe name", Recipe.Name, "Save") is not { Length: > 0 } name) return;
        var recipe = Recipe.ToModel(name.Trim());
        _settings.ToolRecipes.RemoveAll(r => r.Name == recipe.Name);
        _settings.ToolRecipes.Add(recipe);
        _settings.Save();
        Recipes.Clear();
        foreach (var r in _settings.ToolRecipes) Recipes.Add(r);
        Recipe.Name = recipe.Name;
    }

    [RelayCommand]
    void LoadRecipe(ToolRecipe? recipe)
    {
        if (recipe is null) return;
        Recipe.Load(recipe);
        Mode = RecipeMode;
    }

    [RelayCommand]
    void DeleteRecipe(ToolRecipe? recipe)
    {
        if (recipe is null) return;
        _settings.ToolRecipes.Remove(recipe);
        _settings.Save();
        Recipes.Remove(recipe);
    }

    // ---- History ----

    public IReadOnlyList<string> HistoryOf(DevTool tool) => _settings.ToolHistory.TryGetValue(tool.Id, out var list) ? list : [];

    /// <summary>Keeps the input a tool was left with (not for Crypto/Security tools, whose inputs are keys, passwords and tokens).</summary>
    internal void Remember(ToolSession s)
    {
        var input = s.Input.Trim();
        if (input.Length is 0 or > MaxHistoryInput || s.Tool.Category is "Crypto" or "Security" || s.Error is not null) return;
        if (!_settings.ToolHistory.TryGetValue(s.Tool.Id, out var list)) _settings.ToolHistory[s.Tool.Id] = list = [];
        list.Remove(input);
        list.Insert(0, input);
        if (list.Count > HistoryPerTool) list.RemoveRange(HistoryPerTool, list.Count - HistoryPerTool);
        _settings.Save();
    }

    /// <summary>The window is closing: keep the current input, cancel runs.</summary>
    public void OnClosed()
    {
        if (Session is { } s)
        {
            Remember(s);
            s.Cancel();
        }
        Recipe.Cancel();
    }

    [RelayCommand]
    void ClearHistory()
    {
        _settings.ToolHistory.Clear();
        _settings.Save();
        Session?.RefreshHistory();
    }
}

/// <summary>A category on the Tools home page.</summary>
public sealed record ToolCategoryCard(string Name, string Icon, IReadOnlyList<ToolItem> Tools)
{
    public string Count => $"{Tools.Count} tools";
    public string Sample => string.Join(", ", Tools.Take(4).Select(t => t.Name)) + (Tools.Count > 4 ? ", …" : "");
}

/// <summary>A category button of the tools list; picking it filters the list (picking the selected one shows all again).</summary>
public sealed partial class CategoryChip(string name, string icon, ToolsViewModel owner) : ObservableObject
{
    public string Name { get; } = name;
    public string Icon { get; } = icon;
    [ObservableProperty] public partial bool IsSelected { get; set; }
    [RelayCommand] void Pick() => owner.Category = Name == "All" || owner.Category == Name ? null : Name;
}

/// <summary>A labelled value of a tool result (a certificate's subject, a URL's host).</summary>
public sealed record ToolFieldRow(string Key, string Value);

/// <summary>A tool in the list.</summary>
public sealed partial class ToolItem(DevTool tool) : ObservableObject
{
    public DevTool Tool { get; } = tool;
    public string Name => Tool.Name;
    public string Category => Tool.Category;
    /// <summary>The category's Fluent icon name.</summary>
    public string Icon => ToolCatalog.CategoryIcon(Tool.Category);
    [ObservableProperty] public partial bool IsFavorite { get; set; }

    internal bool Matches(string word) =>
        Tool.Name.Contains(word, StringComparison.OrdinalIgnoreCase) || Tool.Category.Contains(word, StringComparison.OrdinalIgnoreCase)
        || Tool.Keywords.Contains(word, StringComparison.OrdinalIgnoreCase) || Tool.Description.Contains(word, StringComparison.OrdinalIgnoreCase);
}

/// <summary>An editable option of a tool or recipe step.</summary>
public sealed partial class ToolOptionField(ToolOption option, string value) : ObservableObject
{
    public ToolOption Option { get; } = option;
    public string Label => Option.Label;
    public IReadOnlyList<string> Choices => Option.Choices ?? [];
    public bool IsChoice => Option.Kind == ToolOptionKind.Choice;
    public bool IsText => Option.Kind == ToolOptionKind.Text;
    public bool IsMultiline => Option.Kind == ToolOptionKind.Multiline;
    public bool IsFlag => Option.Kind == ToolOptionKind.Flag;
    public string Placeholder => Option.Placeholder ?? "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOn))]
    public partial string Value { get; set; } = value;

    public bool IsOn
    {
        get => Value == "true";
        set => Value = value ? "true" : "false";
    }
}

/// <summary>Runs a tool when its input or options change: after <see cref="Debounce"/>, on the pool, the previous run cancelled,
/// and only the newest run's result applied.</summary>
public abstract partial class ToolRunner : ObservableObject
{
    static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(150);
    CancellationTokenSource? _cts;
    int _generation;

    [ObservableProperty] public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial string Elapsed { get; private set; } = "";

    /// <summary>Highlighting for a tool's input or output editor, from its first non-blank character: "Json", "XML" or "" (plain).</summary>
    public static string SyntaxOf(string text)
    {
        foreach (var c in text)
            if (!char.IsWhiteSpace(c)) return c is '{' or '[' ? "Json" : c == '<' ? "XML" : "";
        return "";
    }

    protected abstract bool RunsLive { get; }
    protected abstract Func<CancellationToken, Task<Action>> Work();
    /// <summary>A tool threw (a bug: tools report bad input as a failed result); shown as the error.</summary>
    protected abstract void Failed(string message);

    /// <summary>A change: runs after the debounce when live, else waits for Run.</summary>
    protected void Changed()
    {
        if (RunsLive) Start(Debounce);
    }

    [RelayCommand] void Run() => Start(TimeSpan.Zero);

    public void Cancel() => _cts?.Cancel();

    void Start(TimeSpan delay)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        var generation = ++_generation;
        var work = Work();
        IsRunning = true;
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cts.Token);
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var apply = await work(cts.Token);
                var took = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                await Ui.InvokeAsync(() =>
                {
                    if (generation != _generation) return;
                    apply();
                    Elapsed = took.TotalMilliseconds < 1 ? "< 1 ms" : $"{took.TotalMilliseconds:0} ms";
                    IsRunning = false;
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                await Ui.InvokeAsync(() =>
                {
                    if (generation != _generation) return;
                    Failed(ex.Message);
                    IsRunning = false;
                });
            }
            // Not disposed: Cancel (UI thread) may still reach it after the run ends on the pool, and a source without a timer
            // or wait handle holds nothing to free.
        });
    }
}

/// <summary>The selected tool with its input, options and last result.</summary>
public sealed partial class ToolSession : ToolRunner
{
    readonly ToolsViewModel _owner;

    public ToolSession(DevTool tool, ToolsViewModel owner, string input)
    {
        Tool = tool;
        _owner = owner;
        Options = [.. tool.Options.Select(o => new ToolOptionField(o, o.Default))];
        foreach (var o in Options) o.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ToolOptionField.Value)) Changed(); };
        History = owner.HistoryOf(tool);
        Input = tool.NoInput ? "" : input; // runs once through OnInputChanged
        if (tool.NoInput || input.Length == 0) Changed();
    }

    public DevTool Tool { get; }
    public IReadOnlyList<ToolOptionField> Options { get; }
    public bool HasOptions => Options.Count > 0;
    public bool HasInput => !Tool.NoInput;
    public bool NeedsRun => !Tool.Live;
    public string InputHint => Tool.InputHint.Length > 0 ? Tool.InputHint : "Input";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(InputSyntax))] public partial string Input { get; set; } = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(OutputSyntax))] public partial string Output { get; private set; } = "";
    [ObservableProperty] public partial IReadOnlyList<ToolFieldRow> Fields { get; private set; } = [];
    [ObservableProperty] public partial string? Error { get; private set; }
    /// <summary>Other tools that recognize the input ("Looks like a JWT").</summary>
    [ObservableProperty] public partial IReadOnlyList<DevTool> Suggestions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<string> History { get; private set; } = [];

    public bool HasFields => Fields.Count > 0;
    partial void OnFieldsChanged(IReadOnlyList<ToolFieldRow> value) => OnPropertyChanged(nameof(HasFields));

    partial void OnInputChanged(string value) => Changed();
    public string InputSyntax => SyntaxOf(Input);
    public string OutputSyntax => SyntaxOf(Output);

    protected override bool RunsLive => Tool.Live;

    public ToolArgs Args() => new(Options.ToDictionary(o => o.Option.Key, o => o.Value, StringComparer.Ordinal));

    protected override Func<CancellationToken, Task<Action>> Work()
    {
        var (input, args, tool) = (Input, Args(), Tool);
        var others = _owner.Tools.Select(t => t.Tool).Where(t => t != tool);
        if (input.Length == 0 && !tool.NoInput)
            return _ => Task.FromResult<Action>(() => (Output, Fields, Error, Suggestions) = ("", [], null, []));
        return async ct =>
        {
            var result = await tool.Run(input, args, ct).ConfigureAwait(false);
            var suggestions = ToolCatalog.Detect(others, input, 3);
            return () =>
            {
                (Output, Fields, Error) = (result.Output, [.. (result.Fields ?? []).Select(f => new ToolFieldRow(f.Key, f.Value))], result.Error);
                Suggestions = suggestions;
            };
        };
    }

    protected override void Failed(string message) => (Output, Fields, Error) = ("", [], message);

    internal void RefreshHistory() => History = _owner.HistoryOf(Tool);

    [RelayCommand] void UseHistory(string? input) { if (input is not null) Input = input; }
    [RelayCommand] void CopyOutput() => _ = Ui.CopyTextAsync(Output);
    [RelayCommand] void CopyFields() => _ = Ui.CopyTextAsync(string.Join("\n", Fields.Select(f => $"{f.Key}: {f.Value}")));
    [RelayCommand] static void CopyField(string? value) { if (value is not null) _ = Ui.CopyTextAsync(value); }

    /// <summary>The output becomes the input (decode twice, then format).</summary>
    [RelayCommand]
    void UseOutput()
    {
        if (Output.Length > 0 && HasInput) Input = Output;
    }

    [RelayCommand]
    async Task Paste()
    {
        if (await Ui.GetClipboardTextAsync() is { } text) Input = text;
    }
}

/// <summary>Recipe mode: tools chained on one input; each step's output, error and time shows under it.</summary>
public sealed partial class RecipeViewModel(ToolsViewModel owner) : ToolRunner
{
    public ObservableCollection<RecipeStepViewModel> Steps { get; } = [];
    public IReadOnlyList<DevTool> Chainable { get; } = [.. owner.Tools.Select(t => t.Tool).Where(t => t.Chainable && !t.NoInput && t.Live)];

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(InputSyntax))] public partial string Input { get; set; } = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(OutputSyntax))] public partial string Output { get; private set; } = "";
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial DevTool? ToAdd { get; set; }

    partial void OnInputChanged(string value) => Changed();
    public string InputSyntax => SyntaxOf(Input);
    public string OutputSyntax => SyntaxOf(Output);

    partial void OnToAddChanged(DevTool? value)
    {
        if (value is null) return;
        Add(value, new ToolArgs(ToolCatalog.Defaults(value)));
        ToAdd = null;
    }

    protected override bool RunsLive => true;

    public void Add(DevTool tool, ToolArgs args)
    {
        var step = new RecipeStepViewModel(tool, args, this);
        Steps.Add(step);
        Changed();
    }

    internal void StepChanged() => Changed();

    [RelayCommand]
    void Remove(RecipeStepViewModel? step)
    {
        if (step is null) return;
        Steps.Remove(step);
        Changed();
    }

    [RelayCommand] void MoveUp(RecipeStepViewModel? step) => Move(step, -1);
    [RelayCommand] void MoveDown(RecipeStepViewModel? step) => Move(step, 1);

    void Move(RecipeStepViewModel? step, int by)
    {
        if (step is null) return;
        var i = Steps.IndexOf(step);
        if (i + by < 0 || i + by >= Steps.Count) return;
        Steps.Move(i, i + by);
        Changed();
    }

    [RelayCommand]
    void Clear()
    {
        Steps.Clear();
        Name = "";
        (Output, Error) = ("", null);
    }

    [RelayCommand] void CopyOutput() => _ = Ui.CopyTextAsync(Output);

    protected override void Failed(string message) => (Output, Error) = ("", message);

    public void Load(ToolRecipe recipe)
    {
        Steps.Clear();
        Name = recipe.Name;
        foreach (var (tool, args) in ToolCatalog.Resolve(recipe)) Steps.Add(new RecipeStepViewModel(tool, args, this));
        Changed();
    }

    public ToolRecipe ToModel(string name) => new()
    {
        Name = name,
        Steps = [.. Steps.Select(s => new ToolStep { ToolId = s.Tool.Id, Args = s.Options.ToDictionary(o => o.Option.Key, o => o.Value, StringComparer.Ordinal) })],
    };

    protected override Func<CancellationToken, Task<Action>> Work()
    {
        var input = Input;
        var steps = Steps.ToList();
        var plan = steps.Select(s => (s.Tool, s.Args())).ToList();
        return async ct =>
        {
            var results = await ToolCatalog.RunRecipeAsync(plan, input, ct).ConfigureAwait(false);
            return () =>
            {
                for (var i = 0; i < steps.Count; i++) steps[i].Show(i < results.Count ? results[i] : null);
                var last = results.Count > 0 ? results[^1].Result : null;
                Error = last?.Error is { } e ? $"Step {results.Count} ({results[^1].Tool.Name}): {e}" : null;
                Output = last is { Error: null } ok ? ok.Output : steps.Count == 0 ? input : "";
            };
        };
    }
}

/// <summary>A recipe step: its tool, options and the last run's output.</summary>
public sealed partial class RecipeStepViewModel : ObservableObject
{
    const int Preview = 2_000;

    public RecipeStepViewModel(DevTool tool, ToolArgs args, RecipeViewModel owner)
    {
        Tool = tool;
        Options = [.. tool.Options.Select(o => new ToolOptionField(o, args.Get(o.Key, o.Default)))];
        foreach (var o in Options) o.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ToolOptionField.Value)) owner.StepChanged(); };
    }

    public DevTool Tool { get; }
    public IReadOnlyList<ToolOptionField> Options { get; }
    public bool HasOptions => Options.Count > 0;

    [ObservableProperty] public partial string Output { get; private set; } = "";
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial string Elapsed { get; private set; } = "";
    /// <summary>Not reached: an earlier step failed.</summary>
    [ObservableProperty] public partial bool Skipped { get; private set; }

    public ToolArgs Args() => new(Options.ToDictionary(o => o.Option.Key, o => o.Value, StringComparer.Ordinal));

    internal void Show(RecipeStepResult? r)
    {
        Skipped = r is null;
        Error = r?.Result.Error;
        Output = r is null ? "" : r.Result.Output.Length <= Preview ? r.Result.Output : r.Result.Output[..Preview] + "…";
        Elapsed = r is null ? "" : $"{r.Elapsed.TotalMilliseconds:0.#} ms";
    }
}
