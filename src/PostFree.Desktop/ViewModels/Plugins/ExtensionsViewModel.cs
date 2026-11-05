using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Plugins;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

/// <summary>Which plugins the Extensions window lists. A pending plugin counts as what it is in this run.</summary>
public enum PluginStateFilter { All, Enabled, Disabled, Problems }

/// <summary>
/// The Extensions window: installed plugins as they will be at the next start (<see cref="PluginCatalog.ScanAsync"/>), against what this run has (the startup report for
/// the state, <see cref="PluginRuntime.Plugins"/> for faults so far). Every change takes effect after a restart. All file work is in the catalog, off the UI thread.
/// </summary>
public sealed partial class ExtensionsViewModel : ObservableObject
{
    public ObservableCollection<PluginRowViewModel> Plugins { get; } = [];

    /// <summary>What the search and the state filter leave of <see cref="Plugins"/>: best match first when searching, else by name.</summary>
    public ObservableCollection<PluginRowViewModel> Visible { get; } = [];

    public IReadOnlyList<PluginStateFilter> StateFilters { get; } = Enum.GetValues<PluginStateFilter>();

    [ObservableProperty] public partial PluginRowViewModel? Selected { get; set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial PluginStateFilter StateFilter { get; set; }
    [ObservableProperty] public partial bool IsLoaded { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRestartBanner))]
    public partial bool RestartRequired { get; private set; }

    public bool IsEmpty => IsLoaded && Plugins.Count == 0;
    public bool HasPlugins => Plugins.Count > 0;
    public bool NoMatches => Plugins.Count > 0 && Visible.Count == 0;

    /// <summary>--no-plugins: listed and manageable, none running.</summary>
    public bool SafeMode => PluginService.Current?.Startup.SafeMode == true;
    public bool ShowRestartBanner => RestartRequired && !SafeMode;

    /// <summary>--plugin-dev in this run. Never persisted, and nothing here can turn it on: this only says it is on, and restarts with the flag kept.</summary>
    public string? DevelopmentBanner
    {
        get
        {
            if (PluginService.Current?.Startup.Entries.Where(e => e.Development is not null).ToList() is not { Count: > 0 } entries) return null;
            var loaded = string.Join(", ", entries.Where(e => e.State == PluginState.Enabled).Select(e => e.Manifest?.Name ?? e.Id));
            var broken = entries.Count(e => e.State != PluginState.Enabled);
            return string.Join(" ",
                $"The app started with {PluginService.DevelopmentFlag}.",
                loaded.Length > 0 ? $"Loaded from a copy of its build folder, with no install prompt and your full permissions: {loaded}." : "",
                broken > 0 ? $"{broken} could not load: see its problems below." : "",
                "Rebuild, then restart to load the new build. Without the flag this is all gone.");
        }
    }

    partial void OnIsLoadedChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));
    partial void OnFilterChanged(string value) => ApplyFilter(Selected?.Id);
    partial void OnStateFilterChanged(PluginStateFilter value) => ApplyFilter(Selected?.Id);

    /// <summary>The way back from a search or filter that matches nothing.</summary>
    [RelayCommand]
    void ClearFilter()
    {
        Filter = "";
        StateFilter = PluginStateFilter.All;
    }

    /// <summary>Every word must match, as in the other lists. Rebuilt whole: there are few plugins, and this is per keystroke at most.</summary>
    void ApplyFilter(string? selectId)
    {
        var words = (Filter ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        List<(PluginRowViewModel Row, int Score)> matches = [];
        foreach (var row in Plugins)
        {
            var total = row.Matches(StateFilter) ? 0 : -1;
            foreach (var word in words)
            {
                if (total < 0) break;
                var score = row.Score(word);
                total = score < 0 ? -1 : total + score;
            }
            if (total >= 0) matches.Add((row, total));
        }
        List<PluginRowViewModel> rows = [.. matches.OrderByDescending(m => m.Score).Select(m => m.Row)]; // stable: equal scores stay by name
        if (!Visible.SequenceEqual(rows))
        {
            Visible.Clear();
            foreach (var row in rows) Visible.Add(row);
        }
        OnPropertyChanged(nameof(NoMatches));
        Selected = rows.FirstOrDefault(r => r.Id == selectId) ?? rows.FirstOrDefault();
    }

    public async Task RefreshAsync()
    {
        if (PluginService.Current is not { } service)
        {
            Error = PluginService.StartupFailure is { } why ? $"Plugins could not start: {why}" : null;
            IsLoaded = true;
            return;
        }
        try
        {
            var scanned = await service.Catalog.ScanAsync();
            var selected = Selected?.Id;
            var running = service.Runtime.Plugins;
            // A development plugin takes the row of an installed one with its id for this run. The catalog never hears of it.
            // NOTE: so an update installed meanwhile for that id doesn't show until a start without the flag. A second row for the installed one would show it, at the cost of two rows with one id.
            var development = service.Startup.Entries.Where(e => e.Development is not null).ToList();
            List<PluginRowViewModel> rows =
            [
                .. scanned.Where(e => development.All(d => d.Id != e.Id)).Concat(development)
                    .Select(entry => new PluginRowViewModel(this, entry, service.Startup.Entries.FirstOrDefault(e => e.Id == entry.Id), running.FirstOrDefault(e => e.Id == entry.Id), service.ShellProblems(entry.Id)))
                    .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
            ];
            Plugins.Clear();
            foreach (var row in rows) Plugins.Add(row);
            ApplyFilter(selected);
            RestartRequired = rows.Any(r => r.RestartRequired);
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(HasPlugins));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = $"Could not read the plugins folder: {ex.Message}";
        }
        IsLoaded = true;
    }

    /// <summary>Asks for a .pfplugin file, then <see cref="InstallFileAsync"/>.</summary>
    [RelayCommand]
    async Task InstallFromFile()
    {
        if (await Ui.PickOpenFileAsync("Install a plugin", $"PostFree plugin|*{PluginPackage.Extension}") is { } path) await InstallFileAsync(path);
    }

    /// <summary>Inspects the package, asks for consent, installs. Nothing of the plugin runs, and it takes effect after a restart.
    /// The consent dialog compares with a fresh scan, because what an update newly gains must not depend on how old this list is.</summary>
    public async Task InstallFileAsync(string path)
    {
        if (PluginService.Current is not { } service) return;
        Error = null;
        IsBusy = true;
        try
        {
            var inspection = await PluginPackage.InspectAsync(path);
            var installed = inspection.Manifest is { } manifest ? (await service.Catalog.ScanAsync()).FirstOrDefault(e => e.Id == manifest.Id) : null;
            if (await Ui.ShowDialogAsync(new PluginConsentViewModel(inspection, installed)) != true) return;
            var result = await service.Catalog.InstallAsync(path);
            if (!result.IsValid)
            {
                Error = "Not installed: " + string.Join(" ", result.Errors.Select(e => e.Message));
                return;
            }
            await RefreshAsync();
            // Whatever the filter was, what was just installed shows.
            if (Plugins.FirstOrDefault(p => p.Id == result.Manifest?.Id) is { } added)
            {
                if (!Visible.Contains(added)) ClearFilter();
                Selected = added;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = $"Not installed: {ex.Message}";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand] void Restart() => Ui.Restart();

    /// <summary>Applies one change through the catalog, then reads the list again.</summary>
    internal async Task ChangeAsync(Func<PluginCatalog, Task> change)
    {
        if (PluginService.Current is not { } service) return;
        Error = null;
        try { await change(service.Catalog); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Error = ex.Message;
        }
        await RefreshAsync();
    }
}

/// <summary>One installed plugin in the Extensions window. A row is replaced, not changed, when the list is read again.</summary>
/// <param name="owner">The window's view-model.</param>
/// <param name="entry">The plugin as it will be at the next start.</param>
/// <param name="started">The plugin as this run started it; null when it was installed during this run.</param>
/// <param name="running">The plugin in this run, with activation faults so far.</param>
/// <param name="shellProblems">What the shell found, such as a shortcut that lost to a built-in one.</param>
public sealed partial class PluginRowViewModel(ExtensionsViewModel owner, PluginEntry entry, PluginEntry? started, PluginEntry? running, IReadOnlyList<string> shellProblems)
{
    public string Id => entry.Id;
    public string Name => entry.Manifest?.Name ?? entry.Id;
    /// <summary>What a screen reader says for the row.</summary>
    public override string ToString() => $"{Name} {VersionText}, {StateText}{(IsDevelopment ? ", development" : "")}";

    /// <summary>Loaded from a build folder for this run. It isn't installed, so there is nothing to enable, disable or uninstall.</summary>
    public bool IsDevelopment => entry.Development is not null;

    public string? DevelopmentNote => entry.Development is not { } development ? null : string.Join("\n", new[]
    {
        development.SourceFolder.Length > 0 ? $"Development build from {development.SourceFolder}." : null,
        entry.Directory is { } copy ? $"Running from a copy in {copy}, so the build folder stays free to rebuild." : null,
        development.DataFolder.Length > 0 ? $"Its data folder here is {development.DataFolder}, kept between runs and apart from an installed plugin's." : null,
        development.ReplacesInstalledVersion is { } installed ? $"It stands in for the installed version {installed} in this run. That version's files, state and data are untouched." : null,
    }.OfType<string>());
    public string? Version => entry.Version;
    public string VersionText => entry.PendingVersion is { } pending && pending != entry.Version ? $"{entry.Version} → {pending}" : entry.Version ?? "";
    public string Publisher => entry.Manifest is { } m ? $"{m.Publisher} (unverified)" : "Unknown publisher";

    /// <summary>A newer or older version waits for the restart; <see cref="Version"/> is the one in place now.</summary>
    bool IsChangingVersion => entry.PendingVersion is { } pending && pending != entry.Version;
    public string? Description => entry.Manifest?.Description;
    public IReadOnlyList<string> Contributions { get; } = entry.Manifest is { } m ? PluginContributionText.Describe(m.Contributions) : [];
    public bool HasContributions => Contributions.Count > 0;

    /// <summary>Where this plugin's request hooks run; null when it declares none.</summary>
    public string? HooksScope => entry.Manifest?.Contributions.RequestHooks.Count > 0 ? PluginConsentViewModel.HooksScope : null;

    /// <summary>Activation failed in this run, though the plugin stays enabled and the next start tries again.</summary>
    bool FailedThisRun => entry.State == PluginState.Enabled && running?.State == PluginState.Faulted;

    public string StateText => entry.State switch
    {
        PluginState.Enabled => FailedThisRun ? "Failed" : "Enabled",
        PluginState.Disabled => "Disabled",
        PluginState.Incompatible => "Incompatible",
        PluginState.Invalid => "Invalid",
        PluginState.Faulted => "Failed",
        PluginState.PendingInstall => IsChangingVersion ? "Updates at restart" : "Installs at restart",
        PluginState.PendingUninstall => "Uninstalls at restart",
        _ => entry.State.ToString(),
    };

    public bool IsOk => entry.State == PluginState.Enabled && !FailedThisRun;
    public bool IsPending => entry.State is PluginState.PendingInstall or PluginState.PendingUninstall;
    public bool IsWarning => entry.State == PluginState.Incompatible;
    public bool IsError => entry.State is PluginState.Invalid or PluginState.Faulted || FailedThisRun;

    /// <summary>Faults, load errors and what the shell found. The fault of this run first: it is the newest.</summary>
    public IReadOnlyList<string> Problems { get; } =
    [
        .. new[] { running?.Fault, entry.Fault }.OfType<string>().Distinct(),
        .. entry.Errors.Concat(running?.Errors ?? []).Distinct(),
        .. shellProblems,
    ];
    public bool HasProblems => Problems.Count > 0;

    /// <summary>What the next start would do differently from this run. The state comes from the startup report: an activation failing in this run changes nothing on disk.</summary>
    public bool RestartRequired => IsPending || started is null || started.State != entry.State || started.Version != entry.Version;

    public string? RestartNote => !RestartRequired ? null : entry.State switch
    {
        PluginState.PendingInstall => IsChangingVersion ? $"Version {entry.Version} stays until the app restarts, then {entry.PendingVersion} replaces it." : "Takes effect after a restart.",
        PluginState.PendingUninstall when entry.DeletesData => "Stays until the app restarts. Its data folder is deleted then too.",
        PluginState.PendingUninstall => "Stays until the app restarts. Its data folder is kept for a later reinstall.",
        PluginState.Disabled => "Keeps running until the app restarts.",
        PluginState.Enabled => "Starts after a restart.",
        _ => "Changes after a restart.",
    };

    public bool CanEnable => !IsDevelopment && entry.State is PluginState.Disabled or PluginState.Faulted;
    public bool CanDisable => !IsDevelopment && entry.State == PluginState.Enabled;
    public bool CanUninstall => !IsDevelopment && entry.State != PluginState.PendingUninstall;
    public bool CanCancelUninstall => !IsDevelopment && entry.State == PluginState.PendingUninstall;

    /// <summary>Best of the name, then the publisher, then the description. That one has to contain the word: spread over 2,000 characters, a fuzzy match would match anything.</summary>
    internal int Score(string word)
    {
        var best = FuzzyMatch.Score(word, Name);
        if (entry.Manifest is { } m) best = Math.Max(best, FuzzyMatch.Score(word, m.Publisher) - 10);
        return Description?.Contains(word, StringComparison.OrdinalIgnoreCase) == true ? Math.Max(best, 0) : best;
    }

    internal bool Matches(PluginStateFilter filter)
    {
        var state = IsPending ? started?.State : entry.State;
        return filter switch
        {
            PluginStateFilter.Enabled => state == PluginState.Enabled && !FailedThisRun,
            PluginStateFilter.Disabled => state == PluginState.Disabled,
            PluginStateFilter.Problems => IsError || IsWarning || HasProblems,
            _ => true,
        };
    }

    [RelayCommand] Task Enable() => owner.ChangeAsync(c => c.SetEnabledAsync(Id, true));
    [RelayCommand] Task Disable() => owner.ChangeAsync(c => c.SetEnabledAsync(Id, false));
    [RelayCommand] Task CancelUninstall() => owner.ChangeAsync(c => c.CancelUninstallAsync(Id));

    [RelayCommand]
    async Task Uninstall()
    {
        if (PluginService.Current is not { } service) return;
        var deleteData = await Ui.ConfirmWithOptionAsync($"Uninstall {Name}?",
            "It is removed the next time the app starts. Its data folder is kept unless you tick the box, so a later reinstall finds its settings.",
            $"Also delete its data: everything it saved on this computer, settings and files. This happens at the next start and cannot be undone.\n{service.Catalog.DataFolder(Id)}",
            "Uninstall", danger: true);
        if (deleteData is { } delete) await owner.ChangeAsync(c => c.UninstallAsync(Id, delete));
    }
}
