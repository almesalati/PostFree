using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A panel of sections inside a details tab (Ceph, SDN): each section is read when it shows (again after F5 or a change); reads
/// show their failure in <see cref="Error"/>, changes in an alert; Proxmox tasks run with their log like the pane's.
/// </summary>
public abstract partial class PvePanelViewModel(ProxmoxViewModel proxmox, Func<PveSession?> session) : ObservableObject
{
    readonly HashSet<int> _loaded = [];

    protected ProxmoxViewModel Proxmox { get; } = proxmox;
    protected PveSession? Session => session();

    [ObservableProperty] public partial int Section { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; protected set; }

    partial void OnSectionChanged(int value) => _ = RefreshAsync(false);

    /// <summary>Reads the section on screen (with <paramref name="all"/>, again even if it was read).</summary>
    public async Task RefreshAsync(bool all)
    {
        if (all) _loaded.Clear();
        if (!_loaded.Add(Section)) return;
        var section = Section;
        await Read(c => LoadAsync(c, section));
    }

    protected abstract Task LoadAsync(PveClient client, int section);

    protected Task Reload()
    {
        _loaded.Remove(Section);
        return RefreshAsync(false);
    }

    protected PveClient? Client() => Session is { } s ? Proxmox.Client(s) : null;

    /// <summary>A read; its failure shows in <see cref="Error"/>.</summary>
    protected async Task Read(Func<PveClient, Task> read)
    {
        try
        {
            if (Client() is not { } c) return;
            IsBusy = true;
            await read(c);
            Error = null;
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex)) { Error = ex.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>A read for a form; null after an alert when it fails.</summary>
    protected async Task<T?> ReadForAsync<T>(string what, Func<PveClient, Task<T>> read) where T : class
    {
        try { return Client() is { } c ? await read(c) : null; }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync(what, ex.Message);
            return null;
        }
    }

    /// <summary>A change that answers at once: an alert when it fails; then the section reads again.</summary>
    protected async Task CallAsync(string what, Func<PveClient, CancellationToken, Task> call)
    {
        try
        {
            if (Client() is not { } c) return;
            IsBusy = true;
            await call(c, CancellationToken.None);
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync(what, ex.Message);
        }
        finally { IsBusy = false; }
        await Reload();
    }

    /// <summary>A change Proxmox runs as a task (its UPID): progress and failure as for the pane's actions; then the section reads again.</summary>
    protected async Task RunTaskAsync(string what, Func<PveClient, CancellationToken, Task<string?>> start)
    {
        if (Session is not { } s) return;
        await Proxmox.RunTaskAsync(s, null, "", what, start);
        await Reload();
    }
}
