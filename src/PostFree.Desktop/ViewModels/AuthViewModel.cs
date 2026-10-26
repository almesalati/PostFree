using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>Editable copy of an <see cref="AuthConfig"/>. Views bind fields as <c>{Binding [username]}</c> (keys from <see cref="AuthKeys"/>).</summary>
public sealed partial class AuthViewModel : ObservableObject
{
    readonly TreeItem _owner;
    readonly Dictionary<string, string> _values;

    public AuthViewModel(TreeItem owner)
    {
        _owner = owner;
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
}
