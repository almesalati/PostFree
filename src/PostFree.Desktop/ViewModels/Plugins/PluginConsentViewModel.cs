using PostFree.Core.Plugins;
using PostFree.Plugins;

namespace PostFree.Desktop.ViewModels;

/// <summary>What a plugin's manifest declares, in plain words, for the consent dialog and the Extensions window.</summary>
public static class PluginContributionText
{
    public static IReadOnlyList<string> Describe(PluginContributions c) =>
    [
        .. c.Commands.Select(x => x.Shortcut is { } keys ? $"Adds the command \"{x.Title}\" with the shortcut {keys}" : $"Adds the command \"{x.Title}\""),
        .. c.Panes.Select(x => $"Adds the sidebar pane \"{x.Title}\""),
        .. c.Documents.Select(x => $"Can open the tab \"{x.Title}\""),
        .. c.OptionsPages.Select(x => $"Adds the Preferences page \"{x.Title}\""),
        .. c.HostActions.Select(x => $"Adds the Remote hosts action \"{x.Title}\", which gets a host's name and address but no credentials"),
        .. c.RequestHooks.Select(x => $"Runs on the HTTP and GraphQL requests you send from a tab: \"{x.Title}\""),
        .. c.Importers.Select(x => $"Imports {string.Join(", ", x.FileExtensions)} files: \"{x.Title}\""),
        .. c.StatusBarItems.Select(x => $"Adds the status bar item \"{x.Title}\""),
        .. c.RequestMenuItems.Select(x => $"Adds \"{x.Title}\" to a request's right-click menu, which gets the request's name, method and URL but not its headers, body or secrets"),
        .. c.ResponseViewers.Select(x => $"Adds the response view \"{x.Title}\" for {string.Join(", ", x.ContentTypes)}, which reads the headers and body of a response when you open it there"),
    ];
}

/// <summary>The consent dialog's content: what a package says it is and what installing it means. Reads the inspection only: no plugin code runs and nothing is written.</summary>
public sealed class PluginConsentViewModel(PluginInspection inspection, string? installedVersion = null)
{
    public const string TrustTitle = "This is a warning, not a sandbox";
    public const string TrustWarning = "Plugins run inside PostFree with your full permissions. This one will be able to read any file you can, use the network and reach into the app itself. Install it only if you trust where it came from.";
    public const string HooksTitle = "It can read and change every request you send from a tab";
    public const string HooksWarning = "It declares request hooks. They see each request as it is sent, including Authorization headers, tokens and other secrets, and they can change it. " + HooksScope;
    /// <summary>Where hooks run, in both the consent dialog and the Extensions window: a request signed in one place and not another is a surprise otherwise.</summary>
    public const string HooksScope = "They run only when you send an HTTP or GraphQL request from its tab. Collection runs, monitors, scripts, OAuth2 token requests and WebSocket, gRPC, SSE, Socket.IO and MQTT sessions send without them, so a request they sign or change from its tab goes out unchanged from those.";

    public string Name => Manifest?.Name ?? "Unknown plugin";
    public string Version => Manifest?.Version ?? "";
    /// <summary>There is no signing, so the name is only what the package says.</summary>
    public string Publisher => Manifest is { } m ? $"{m.Publisher} (unverified: a package can claim any name)" : "";
    public string? Description => Manifest?.Description;
    public string? Update => installedVersion is { } v && v != Manifest?.Version ? $"Replaces version {v}, which stays until the app restarts." : null;
    public IReadOnlyList<string> Contributions { get; } = inspection.Manifest is { } manifest ? PluginContributionText.Describe(manifest.Contributions) : [];
    public bool HasNoContributions => Manifest is not null && Contributions.Count == 0;

    public bool HasManifest => Manifest is not null;
    public bool DeclaresRequestHooks => Manifest?.Contributions.RequestHooks.Count > 0;

    /// <summary>The app's contract does not fit; installing would be refused.</summary>
    public string? ApiWarning => Manifest is { } m && !PluginApiCompatibility.IsCompatible(m.ApiVersion, PluginApi.Version)
        ? $"This plugin needs contract version {m.ApiVersion}, and this version of PostFree has {PluginApi.Version}. It cannot be installed." : null;

    /// <summary>Validation errors; they block the install.</summary>
    public IReadOnlyList<string> Errors { get; } = [.. inspection.Errors.Select(e => e.ToString())];
    public bool HasErrors => Errors.Count > 0;

    /// <summary>The package's own warnings, the unsigned one above all.</summary>
    public IReadOnlyList<string> Warnings { get; } = inspection.Warnings;

    public bool CanInstall => inspection.IsValid && Manifest is not null && ApiWarning is null;

    PluginManifest? Manifest => inspection.Manifest;
}
