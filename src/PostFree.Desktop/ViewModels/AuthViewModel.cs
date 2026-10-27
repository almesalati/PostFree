using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;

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
        _stored = workspace.State.GetToken(owner.Id);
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
            if (key == AuthKeys.AccessToken) OnPropertyChanged(nameof(StoredTokenStatus));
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
        OnPropertyChanged(nameof(StoredTokenStatus));
    }

    // ---- OAuth2 token fetched for this item: kept in .postfree/state.json (LocalState), never in the workspace files ----

    OAuth2Token? _stored;

    public bool HasStoredToken => _stored is not null;

    /// <summary>E.g. "Token stored on this device, fetched 10:42, expires in 55 min." Computed when shown, not ticking.</summary>
    public string StoredTokenStatus
    {
        get
        {
            if (_stored is not { } t) return "";
            var text = $"Token stored on this device, fetched {t.FetchedAt.ToLocalTime():t}";
            if (t.ExpiresAt is { } e)
                text += t.Expired ? $", expired {e.ToLocalTime():t}" : $", expires in {Math.Max(1, (int)Math.Ceiling((e - DateTimeOffset.UtcNow).TotalMinutes))} min";
            return text + (this[AuthKeys.AccessToken].Length > 0 ? ". Not used while the Access token field is set." : ".");
        }
    }

    void StoredTokenChanged()
    {
        _stored = _workspace.State.GetToken(_owner.Id);
        OnPropertyChanged(nameof(HasStoredToken));
        OnPropertyChanged(nameof(StoredTokenStatus));
    }

    [RelayCommand]
    void ClearStoredToken()
    {
        _workspace.State.RemoveToken(_owner.Id);
        _workspace.SaveState();
        StoredTokenChanged();
    }

    [RelayCommand]
    Task CopyStoredToken() => _stored is { } t ? Ui.CopyTextAsync(t.Token) : Task.CompletedTask;

    /// <summary>OAuth2: fetches a token with the current (unsaved) settings and stores it on this device for this item. A
    /// non-variable value in the Access token field (typed, or fetched there by older builds) is cleared, which marks the tab
    /// dirty; a variable there is kept.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    async Task GetAccessToken(CancellationToken ct)
    {
        try
        {
            var token = await _workspace.Engine.GetOAuth2TokenAsync(ToModel(), _workspace.CreateVariableContext(_owner), ct);
            _workspace.State.SetToken(_owner.Id, token);
            _workspace.SaveState();
            if (!this[AuthKeys.AccessToken].Contains("{{", StringComparison.Ordinal)) this[AuthKeys.AccessToken] = "";
            StoredTokenChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or UriFormatException
            or System.Net.HttpListenerException or System.ComponentModel.Win32Exception)
        {
            await Ui.AlertAsync("PostFree", $"Could not get an access token: {ex.Message}");
        }
    }
}
