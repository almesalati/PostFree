using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Plugins;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The Extensions window: installed plugins as they will be at the next start (<see cref="PluginCatalog.ScanAsync"/>), against what this run has (the startup report for
/// the state, <see cref="PluginRuntime.Plugins"/> for faults so far). Every change takes effect after a restart. All file work is in the catalog, off the UI thread.
/// </summary>
public sealed partial class ExtensionsViewModel : ObservableObject
{
    public ObservableCollection<PluginRowViewModel> Plugins { get; } = [];

    [ObservableProperty] public partial PluginRowViewModel? Selected { get; set; }
    [ObservableProperty] public partial bool IsLoaded { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRestartBanner))]
    public partial bool RestartRequired { get; private set; }

    public bool IsEmpty => IsLoaded && Plugins.Count == 0;
    public bool HasPlugins => Plugins.Count > 0;

    /// <summary>--no-plugins: listed and manageable, none running.</summary>
    public bool SafeMode => PluginService.Current?.Startup.SafeMode == true;
    public bool ShowRestartBanner => RestartRequired && !SafeMode;

    partial void OnIsLoadedChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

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
            List<PluginRowViewModel> rows =
            [
                .. scanned
                    .Select(entry => new PluginRowViewModel(this, entry, service.Startup.Entries.FirstOrDefault(e => e.Id == entry.Id), running.FirstOrDefault(e => e.Id == entry.Id), service.ShellProblems(entry.Id)))
                    .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
            ];
            Plugins.Clear();
            foreach (var row in rows) Plugins.Add(row);
            Selected = rows.FirstOrDefault(r => r.Id == selected) ?? rows.FirstOrDefault();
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

    /// <summary>Inspects the package, asks for consent, installs. Nothing of the plugin runs, and it takes effect after a restart.</summary>
    public async Task InstallFileAsync(string path)
    {
        if (PluginService.Current is not { } service) return;
        Error = null;
        IsBusy = true;
        try
        {
            var inspection = await PluginPackage.InspectAsync(path);
            var installed = inspection.Manifest is { } manifest ? Plugins.FirstOrDefault(p => p.Id == manifest.Id)?.Version : null;
            if (await Ui.ShowDialogAsync(new PluginConsentViewModel(inspection, installed)) != true) return;
            var result = await service.Catalog.InstallAsync(path);
            if (!result.IsValid)
            {
                Error = "Not installed: " + string.Join(" ", result.Errors.Select(e => e.Message));
                return;
            }
            await RefreshAsync();
            Selected = Plugins.FirstOrDefault(p => p.Id == result.Manifest?.Id) ?? Selected;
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
    public override string ToString() => $"{Name} {VersionText}, {StateText}";
    public string? Version => entry.Version;
    public string VersionText => entry.PendingVersion is { } pending && pending != entry.Version ? $"{entry.Version} → {pending}" : entry.Version ?? "";
    public string Publisher => entry.Manifest is { } m ? $"{m.Publisher} (unverified)" : "Unknown publisher";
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
        PluginState.PendingInstall => "Installs at restart",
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
        PluginState.PendingInstall => "Takes effect after a restart.",
        PluginState.PendingUninstall => "Stays until the app restarts. Its data folder is kept for a later reinstall.",
        PluginState.Disabled => "Keeps running until the app restarts.",
        PluginState.Enabled => "Starts after a restart.",
        _ => "Changes after a restart.",
    };

    public bool CanEnable => entry.State is PluginState.Disabled or PluginState.Faulted;
    public bool CanDisable => entry.State == PluginState.Enabled;
    public bool CanUninstall => entry.State != PluginState.PendingUninstall;
    public bool CanCancelUninstall => entry.State == PluginState.PendingUninstall;

    [RelayCommand] Task Enable() => owner.ChangeAsync(c => c.SetEnabledAsync(Id, true));
    [RelayCommand] Task Disable() => owner.ChangeAsync(c => c.SetEnabledAsync(Id, false));
    [RelayCommand] Task CancelUninstall() => owner.ChangeAsync(c => c.CancelUninstallAsync(Id));

    [RelayCommand]
    async Task Uninstall()
    {
        if (await Ui.ConfirmAsync($"Uninstall {Name}?", "It is removed the next time the app starts. Its data folder is kept, so a later reinstall finds its settings.", "Uninstall", danger: true))
            await owner.ChangeAsync(c => c.UninstallAsync(Id));
    }
}
