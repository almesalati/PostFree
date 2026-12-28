using PostFree.Core.Plugins;
using PostFree.Plugins;

namespace PostFree.Desktop.ViewModels;

/// <summary>What a plugin's manifest declares, in plain words, for the consent dialog and the Extensions window.</summary>
public static class PluginContributionText
{
    public static IReadOnlyList<string> Describe(PluginManifest m) => [.. m.Permissions.Select(DescribePermission), .. Describe(m.Contributions)];

    internal static string DescribePermission(string permission) => permission switch
    {
        PluginPermissions.Requests => "Can list and send the open workspace's requests, with your variables and secrets, read the responses, and add collections",
        PluginPermissions.Variables => "Can read and set the open workspace's variables, secrets included",
        _ => $"Asks for the permission \"{permission}\"",
    };

    static IReadOnlyList<string> Describe(PluginContributions c) =>
    [
        .. c.Commands.Select(x => x.Shortcut is { } keys ? $"Adds the command \"{x.Title}\" with the shortcut {keys}" : $"Adds the command \"{x.Title}\""),
        .. c.Panes.Select(x => $"Adds the sidebar pane \"{x.Title}\""),
        .. c.Documents.Select(x => $"Can open the tab \"{x.Title}\""),
        .. c.OptionsPages.Select(x => $"Adds the Preferences page \"{x.Title}\""),
        .. c.HostActions.Select(x => $"Adds the Remote hosts action \"{x.Title}\", which gets a host's name and address but no credentials"),
        .. c.RequestHooks.Select(x => $"Runs on the HTTP and GraphQL requests you send from a tab{(x.Unattended ? ", and on those of collection runs and monitors on this computer" : "")}: \"{x.Title}\""),
        .. c.Importers.Select(x => $"Imports {string.Join(", ", x.FileExtensions)} files: \"{x.Title}\""),
        .. c.StatusBarItems.Select(x => $"Adds the status bar item \"{x.Title}\""),
        .. c.RequestMenuItems.Select(x => $"Adds \"{x.Title}\" to a request's right-click menu, which gets the request's name, method and URL but not its headers, body or secrets"),
        .. c.ResponseViewers.Select(x => $"Adds the response view \"{x.Title}\" for {string.Join(", ", x.ContentTypes)}, which reads the headers and body of a response when you open it there"),
        .. c.McpTools.Select(x => $"Adds the MCP tool \"{x.Title}\", which MCP clients can call while the MCP server is on"),
    ];
}

/// <summary>The consent dialog's content: what a package says it is and what installing it means. Reads the inspection only: no plugin code runs and nothing is written.</summary>
/// <param name="inspection">The package.</param>
/// <param name="installed">The installed plugin with this id, if any: what an update is compared with. With an update pending, that is still the version in place, so nothing the user would run for the first time goes unmentioned.</param>
public sealed class PluginConsentViewModel(PluginInspection inspection, PluginEntry? installed = null)
{
    public const string TrustTitle = "This is a warning, not a sandbox";
    public const string TrustWarning = "Plugins run inside PostFree with your full permissions. This one will be able to read any file you can, use the network and reach into the app itself. Install it only if you trust where it came from.";
    public const string HooksTitle = "It can read and change every request you send from a tab";
    public const string UnattendedHooksTitle = "It can read and change every request you send from a tab, and those of collection runs and monitors";
    const string HooksAccess = "It declares request hooks. They see each request as it is sent, including Authorization headers, tokens and other secrets, and they can change it. ";
    public const string HooksWarning = HooksAccess + HooksScope;
    /// <summary>Where hooks run, in both the consent dialog and the Extensions window: a request signed in one place and not another is a surprise otherwise.</summary>
    public const string HooksScope = "They run only when you send an HTTP or GraphQL request from its tab. Collection runs, monitors, scripts, OAuth2 token requests and WebSocket, gRPC, SSE, Socket.IO and MQTT sessions send without them, so a request they sign or change from its tab goes out unchanged from those.";
    /// <summary><see cref="HooksScope"/> for a plugin with a hook that declares <c>unattended</c>; its list of contributions says which.</summary>
    public const string UnattendedHooksScope = "They run when you send an HTTP or GraphQL request from its tab, and those listed with collection runs and monitors also run there, on this computer, with nobody asked. Monitors on the server, scripts, OAuth2 token requests and WebSocket, gRPC, SSE, Socket.IO and MQTT sessions send without them.";

    static bool RunsUnattended(PluginManifest? m) => m?.Contributions.RequestHooks.Any(h => h.Unattended) == true;

    /// <summary>Where the request hooks of <paramref name="m"/> run; null when it declares none.</summary>
    public static string? ScopeOf(PluginManifest? m) => m?.Contributions.RequestHooks.Count > 0 ? RunsUnattended(m) ? UnattendedHooksScope : HooksScope : null;

    public string HooksHeading => RunsUnattended(Manifest) ? UnattendedHooksTitle : HooksTitle;
    string Hooks => HooksAccess + ScopeOf(Manifest);

    public const string NewTitle = "New in this version";
    public const string DowngradeTitle = "This is an older version";
    public const string RefusalTitle = "Nothing to install";

    public string Name => Manifest?.Name ?? "Unknown plugin";
    public string Version => Manifest?.Version ?? "";
    /// <summary>There is no signing, so the name is only what the package says.</summary>
    public string Publisher => Manifest is { } m ? $"{m.Publisher} (unverified: a package can claim any name)" : "";
    public string? Description => Manifest?.Description;
    /// <summary>The version in place. Null for a first install, which also covers a broken install with no folder for its version.</summary>
    string? From => installed is { Directory: not null } && Manifest is not null ? installed.Version : null;
    int Order => From is { } from ? PluginVersion.Compare(Manifest!.Version, from) : 0;
    bool IsUpdate => From is not null && Order > 0;
    public bool IsDowngrade => From is not null && Order < 0;
    public bool ChangesVersion => IsUpdate || IsDowngrade;

    /// <summary>The dialog's heading, and with <see cref="ActionText"/> what it is asking.</summary>
    public string Heading => ChangesVersion ? $"{ActionText} {Name} from {From} to {Version}" : Name;
    public string ActionText => IsUpdate ? "Update" : IsDowngrade ? "Downgrade" : "Install";
    public string WindowTitle => $"{ActionText} plugin";

    public string? Update => !ChangesVersion ? null
        : installed!.PendingVersion is { } pending && pending != From ? $"Version {From} stays until the app restarts, then this replaces it. This also replaces the waiting update to {pending}."
        : $"Version {From} stays until the app restarts, then this replaces it.";

    public string? DowngradeWarning => IsDowngrade ? $"Version {From} is installed, and this one is older. Its data folder is kept, and data saved by the newer version may not suit it." : null;

    /// <summary>Why this package has nothing to do here. Said up front, rather than as a refusal after the user agreed.</summary>
    public string? Refusal => Manifest is not { } m || installed is null ? null
        : installed.State == PluginState.PendingUninstall ? $"{m.Name} is being uninstalled. Restart the app, then install it again."
        : installed.PendingVersion == m.Version && installed.Version != m.Version ? $"{m.Name} {m.Version} is already waiting to install. Restart the app to apply it."
        : From is not null && Order == 0 ? $"{m.Name} {From} is already installed. To reinstall it, uninstall it and restart first, or use a package with a new version number."
        : null;

    public IReadOnlyList<string> Contributions { get; } = inspection.Manifest is { } manifest ? PluginContributionText.Describe(manifest) : [];
    public bool HasNoContributions => Manifest is not null && Contributions.Count == 0;

    IReadOnlyList<string> Before => field ??= installed?.Manifest is { } before ? PluginContributionText.Describe(before) : [];

    /// <summary>What this version does that the one in place doesn't, in the same words as <see cref="Contributions"/>. Compared as text, so a new shortcut or file type counts, and so does every kind of contribution.</summary>
    public IReadOnlyList<string> NewContributions => field ??= ChangesVersion ? [.. Contributions.Except(Before)] : [];

    public IReadOnlyList<string> RemovedContributions => field ??= ChangesVersion ? [.. Before.Except(Contributions)] : [];

    /// <summary>The prominent callout for <see cref="NewContributions"/>; an update must not quietly gain anything.</summary>
    public string? NewWarning => NewContributions.Count == 0 ? null
        : $"Version {From} did not do any of this:\n" + string.Join('\n', NewContributions.Select(c => "• " + c));

    public string? UnchangedNote => ChangesVersion && NewContributions.Count == 0 && RemovedContributions.Count == 0 ? $"It adds the same things as version {From}." : null;

    /// <summary>A hook the version in place doesn't declare: access to requests and secrets it doesn't have now.</summary>
    public bool GainsRequestHooks => ChangesVersion && Manifest!.Contributions.RequestHooks.Any(h => installed?.Manifest?.Contributions.RequestHooks.Any(old => old.Id == h.Id) != true);

    /// <summary>The same warning a fresh install gets; for an update that gains hooks, it starts by saying they are new.</summary>
    public string HooksMessage => GainsRequestHooks ? $"New in this version: {From} has no such access. {Hooks}" : Hooks;

    public const string AccessTitle = "It can use your workspace";

    /// <summary>What its permissions reach, as prominent as the hooks' warning. For an update that gains one, it starts by saying so.</summary>
    public string? AccessWarning
    {
        get
        {
            if (Manifest is not { Permissions.Count: > 0 } m || Refusal is not null) return null;
            var gains = ChangesVersion && m.Permissions.Except(installed?.Manifest?.Permissions ?? []).Any();
            return (gains ? $"New in this version: {From} has less access. " : "") + string.Join(". ", m.Permissions.Distinct().Select(PluginContributionText.DescribePermission)) + ".";
        }
    }

    public bool HasManifest => Manifest is not null;
    public bool DeclaresRequestHooks => Manifest?.Contributions.RequestHooks.Count > 0;

    /// <summary>With nothing to install there is nothing to warn about: the warnings only bury the reason.</summary>
    public bool ShowsTrustWarning => HasManifest && Refusal is null;
    public bool ShowsHooksWarning => DeclaresRequestHooks && Refusal is null;

    /// <summary>The app's contract does not fit; installing would be refused.</summary>
    public string? ApiWarning => Manifest is { } m && !PluginApiCompatibility.IsCompatible(m.ApiVersion, PluginApi.Version)
        ? $"This plugin needs contract version {m.ApiVersion}, and this version of PostFree has {PluginApi.Version}. It cannot be installed." : null;

    /// <summary>Validation errors; they block the install.</summary>
    public IReadOnlyList<string> Errors { get; } = [.. inspection.Errors.Select(e => e.ToString())];
    public bool HasErrors => Errors.Count > 0;

    /// <summary>The package's own warnings, the unsigned one above all.</summary>
    public IReadOnlyList<string> Warnings { get; } = inspection.Warnings;

    public bool CanInstall => inspection.IsValid && Manifest is not null && ApiWarning is null && Refusal is null;

    PluginManifest? Manifest => inspection.Manifest;
}
