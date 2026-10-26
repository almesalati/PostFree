using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>Editable copy of an <see cref="AuthConfig"/>. Views bind fields as <c>{Binding [username]}</c> (keys from <see cref="AuthKeys"/>).</summary>
public sealed partial class AuthViewModel : ObservableObject
{
    readonly TreeItem _owner;
    readonly WorkspaceViewModel _workspace;
    readonly Dictionary<string, string> _values;

    public AuthViewModel(TreeItem owner, WorkspaceViewModel workspace)
    {
        _owner = owner;
        _workspace = workspace;
        Type = owner.Auth.Type;
        _values = new(owner.Auth.Values);
    }

    public static AuthType[] Types { get; } = Enum.GetValues<AuthType>();
    public static string[] ApiKeyLocations { get; } = ["header", "query"];
    public static string[] GrantTypes { get; } = ["client_credentials", "authorization_code", "password"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InheritedFrom))]
    public partial AuthType Type { get; set; }

    public string this[string key]
    {
        get => _values.GetValueOrDefault(key, "");
        set
        {
            if (this[key] == value) return;
            if (value.Length == 0) _values.Remove(key); else _values[key] = value;
            OnPropertyChanged("Item[]");
        }
    }

    /// <summary>For Inherit: which ancestor the effective auth comes from.</summary>
    public string InheritedFrom
    {
        get
        {
            var source = _owner.Parent?.Chain().LastOrDefault(i => i.Auth.Type != AuthType.Inherit);
            return source is null
                ? "No auth is set on any parent, so this request is sent without auth."
                : $"Using {source.Auth.Type} auth from \"{source.Name}\".";
        }
    }

    public AuthConfig ToModel() => new() { Type = Type, Values = new(_values) };

    /// <summary>Replaces the edited values (tab reload or draft restore).</summary>
    public void Load(AuthConfig config)
    {
        Type = config.Type;
        _values.Clear();
        foreach (var (k, v) in config.Values) _values[k] = v;
        OnPropertyChanged("Item[]");
    }

    /// <summary>OAuth2: fetches a token with the current (unsaved) settings into the access token field, which marks the tab dirty.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    async Task GetAccessToken(CancellationToken ct)
    {
        try
        {
            this[AuthKeys.AccessToken] = await _workspace.Engine.GetOAuth2TokenAsync(ToModel(), _workspace.CreateVariableContext(_owner), ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or UriFormatException
            or System.Net.HttpListenerException or System.ComponentModel.Win32Exception)
        {
            await Dialogs.ErrorAsync($"Could not get an access token: {ex.Message}");
        }
    }
}
