using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>A choice in a settings combo box; a null <see cref="Value"/> is "use the app-wide default".</summary>
public sealed record OptionChoice(string Label, string? Value)
{
    public override string ToString() => Label;
}

/// <summary>Settings tab: per-request overrides of Preferences → Requests (Http/GraphQL), saved as <see cref="RequestItem.Settings"/>.</summary>
public sealed partial class RequestTabViewModel
{
    /// <summary>The app-wide values the "Default" choices and placeholders name.</summary>
    static HttpOptions AppHttp => AppSettings.Current?.Preferences.Http ?? HttpOptions.Default;

    static OptionChoice[] Toggle(bool appValue) => [new($"Default ({(appValue ? "on" : "off")})", null), new("On", "true"), new("Off", "false")];

    public OptionChoice[] FollowRedirectsChoices { get; } = Toggle(AppHttp.FollowRedirects);
    public OptionChoice[] ValidateCertificatesChoices { get; } = Toggle(AppHttp.ValidateCertificates);
    public OptionChoice[] HttpVersionChoices { get; } =
        [new($"Default ({VersionLabel(AppHttp.HttpVersion)})", null), new("Automatic", "Default"), new("HTTP/1.1", "1.1"), new("HTTP/2", "2"), new("HTTP/3", "3")];

    static string VersionLabel(string v) => v == "Default" ? "automatic" : "HTTP/" + v;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSettings))]
    public partial OptionChoice? FollowRedirectsChoice { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSettings))]
    public partial OptionChoice? ValidateCertificatesChoice { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSettings))]
    public partial OptionChoice? HttpVersionChoice { get; set; }

    /// <summary>Milliseconds; empty = the app-wide timeout.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSettings))]
    public partial string TimeoutSetting { get; set; } = "";

    /// <summary>Empty = the app-wide limit.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSettings))]
    public partial string MaxRedirectsSetting { get; set; } = "";

    public string TimeoutPlaceholder => AppHttp.TimeoutMs > 0 ? $"Default ({AppHttp.TimeoutMs} ms)" : "Default (no timeout)";
    public string MaxRedirectsPlaceholder => $"Default ({AppHttp.MaxRedirects})";

    /// <summary>Any override set: the tab header shows a dot.</summary>
    public bool HasSettings => SettingsModel() is not null;

    void FillSettings(RequestSettings? s)
    {
        FollowRedirectsChoice = Choose(FollowRedirectsChoices, Bool(s?.FollowRedirects));
        ValidateCertificatesChoice = Choose(ValidateCertificatesChoices, Bool(s?.ValidateCertificates));
        HttpVersionChoice = Choose(HttpVersionChoices, s?.HttpVersion);
        TimeoutSetting = s?.TimeoutMs?.ToString(CultureInfo.InvariantCulture) ?? "";
        MaxRedirectsSetting = s?.MaxRedirects?.ToString(CultureInfo.InvariantCulture) ?? "";

        static string? Bool(bool? b) => b switch { true => "true", false => "false", null => null };
        static OptionChoice Choose(OptionChoice[] choices, string? value) => Array.Find(choices, c => c.Value == value) ?? choices[0];
    }

    /// <summary>The overrides as saved; null when none is set (the file then has no "settings").</summary>
    RequestSettings? SettingsModel()
    {
        var s = new RequestSettings
        {
            FollowRedirects = FollowRedirectsChoice?.Value is { } f ? f == "true" : null,
            ValidateCertificates = ValidateCertificatesChoice?.Value is { } v ? v == "true" : null,
            HttpVersion = HttpVersionChoice?.Value,
            TimeoutMs = Number(TimeoutSetting, 0),
            MaxRedirects = Number(MaxRedirectsSetting, 1),
        };
        return s.IsEmpty ? null : s;

        static int? Number(string text, int min) =>
            int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Max(min, n) : null;
    }

    /// <summary>Back to the app-wide defaults.</summary>
    [RelayCommand]
    void ResetSettings() => FillSettings(null);
}
