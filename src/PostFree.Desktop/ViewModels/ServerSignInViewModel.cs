using System.Net;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>A dialog view-model that asks its window to close (<see cref="Ui.ShowDialogAsync"/> wires it).</summary>
public interface ICloseable
{
    event Action? CloseRequested;
}

/// <summary>Sign-in / register dialog.</summary>
public sealed partial class ServerSignInViewModel(ServerSession session) : ObservableObject, ICloseable
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial string ServerUrl { get; set; } = session.ServerUrl;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial string Email { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubmitText))]
    public partial bool IsRegister { get; set; }

    [ObservableProperty] public partial string DisplayName { get; set; } = "";
    [ObservableProperty] public partial string Error { get; set; } = "";

    public string SubmitText => IsRegister ? "Create account" : "Sign in";

    public event Action? CloseRequested;

    bool CanSubmit() => Uri.TryCreate(ServerUrl, UriKind.Absolute, out _) && Email.Contains('@') && Password.Length > 0;

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    async Task Submit()
    {
        Error = "";
        try
        {
            await session.SignInAsync(ServerUrl.Trim(), Email.Trim(), Password, IsRegister, DisplayName);
            CloseRequested?.Invoke();
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            Error = "Wrong email or password.";
        }
        catch (HttpRequestException ex)
        {
            Error = ex.StatusCode is null ? $"Can't reach {ServerUrl}: {ex.Message}" : ex.Message;
        }
        catch (TaskCanceledException)
        {
            Error = $"{ServerUrl} did not respond.";
        }
    }
}
