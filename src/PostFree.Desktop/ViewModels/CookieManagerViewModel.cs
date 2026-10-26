using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;

namespace PostFree.Desktop.ViewModels;

/// <summary>Lists the workspace HttpEngine's cookies; deletes and clears are saved to .postfree/ via <paramref name="save"/>.</summary>
public sealed partial class CookieManagerViewModel(CookieContainer jar, Action save)
{
    public ObservableCollection<Cookie> Cookies { get; } = [.. CookieJar.List(jar)];

    [RelayCommand]
    void Delete(Cookie? cookie)
    {
        if (cookie is null) return;
        CookieJar.Delete(jar, cookie);
        Cookies.Remove(cookie);
        save();
    }

    [RelayCommand]
    void Clear()
    {
        CookieJar.Clear(jar);
        Cookies.Clear();
        save();
    }
}
