using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Lists the workspace HttpEngine's cookies. Expiring a Cookie instance makes the container drop it.</summary>
// wave 2: CookieJar persistence; deletes/clears here should then be saved to .postfree/.
public sealed partial class CookieManagerViewModel(CookieContainer jar)
{
    public ObservableCollection<Cookie> Cookies { get; } = [.. jar.GetAllCookies().Cast<Cookie>()];

    [RelayCommand]
    void Delete(Cookie? cookie)
    {
        if (cookie is null) return;
        cookie.Expired = true;
        Cookies.Remove(cookie);
    }

    [RelayCommand]
    void Clear()
    {
        foreach (Cookie c in jar.GetAllCookies()) c.Expired = true;
        Cookies.Clear();
    }
}
