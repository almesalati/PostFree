using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The workspaces home (File > All workspaces, and the start page when none is open): every workspace this app knows, as cards
/// with name, folder, counts and state. Opening one shows its collections home (<see cref="WorkspaceHomeViewModel"/>). The
/// cards are read on the pool (a few directory listings per workspace) and refreshed each time the page is shown.
/// </summary>
public sealed partial class WorkspacesHomeViewModel(MainViewModel main, AppSettings settings) : ObservableObject
{
    int _generation;

    public ObservableCollection<WorkspaceCard> Cards { get; } = [];

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool IsLoading { get; private set; }

    public IEnumerable<WorkspaceCard> Filtered => Search.Length == 0 ? Cards
        : Cards.Where(c => c.Name.Contains(Search, StringComparison.OrdinalIgnoreCase) || c.Root.Contains(Search, StringComparison.OrdinalIgnoreCase));

    partial void OnSearchChanged(string value) => OnPropertyChanged(nameof(Filtered));

    /// <summary>"3 workspaces".</summary>
    public string Summary => Cards.Count == 1 ? "1 workspace" : $"{Cards.Count} workspaces";

    /// <summary>Reads every known workspace's card off the UI thread; a newer refresh wins over a slower older one.</summary>
    public async Task RefreshAsync()
    {
        var generation = ++_generation;
        var roots = settings.RecentWorkspaces.ToArray();
        var open = main.Workspace?.Workspace.Root;
        var server = settings.ServerWorkspaces.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        IsLoading = Cards.Count == 0;
        var cards = await Task.Run(() => roots.Select(r => WorkspaceCard.Read(r, open, server.Contains(r))).ToList());
        if (generation != _generation) return;
        Cards.Clear();
        foreach (var c in cards) Cards.Add(c);
        IsLoading = false;
        OnPropertyChanged(nameof(Filtered));
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>Opens the workspace (or returns to it when it's the open one) on its collections home.</summary>
    [RelayCommand]
    Task Open(WorkspaceCard? card) => card is null ? Task.CompletedTask : main.OpenWorkspaceHomeAsync(card.Root);

    [RelayCommand]
    async Task Forget(WorkspaceCard? card)
    {
        if (card is null || card.IsOpen) return;
        settings.RecentWorkspaces.RemoveAll(r => string.Equals(r, card.Root, StringComparison.OrdinalIgnoreCase));
        settings.Save();
        main.RefreshRecents();
        await RefreshAsync();
    }

    [RelayCommand] static Task Reveal(WorkspaceCard? card) => card is null ? Task.CompletedTask : Ui.OpenFolderAsync(card.Root);
}

/// <summary>One workspace on the workspaces home.</summary>
public sealed record WorkspaceCard(string Root, string Name, int Collections, int Requests, int Environments, DateTime? Modified,
    bool IsOpen, bool IsShared, bool IsMissing)
{
    public string Counts => IsMissing ? "Folder not found"
        : $"{Plural(Collections, "collection")} · {Plural(Requests, "request")} · {Plural(Environments, "environment")}";
    public string ModifiedText => Modified is { } m ? "Changed " + Ago(DateTime.Now - m) : "";

    internal static WorkspaceCard Read(string root, string? open, bool shared)
    {
        var name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var isOpen = open is not null && string.Equals(Path.GetFullPath(open).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        try
        {
            var info = Path.Combine(root, WorkspaceStore.WorkspaceFile);
            if (!File.Exists(info)) return new(root, name, 0, 0, 0, null, isOpen, shared, IsMissing: true);
            if (WorkspaceStore.ReadFile<WorkspaceInfo>(info) is { Name.Length: > 0 } wi) name = wi.Name;
            string collections = Path.Combine(root, "collections"), environments = Path.Combine(root, "environments");
            int Count(string dir, string pattern, SearchOption option) => Directory.Exists(dir) ? Directory.EnumerateFiles(dir, pattern, option).Count() : 0;
            var collectionCount = Directory.Exists(collections) ? Directory.EnumerateDirectories(collections).Count() : 0;
            // Newest of the workspace file and the collection folders: a cheap "last changed" without walking every file or git.
            DateTime modified = File.GetLastWriteTime(info);
            if (Directory.Exists(collections))
                foreach (var d in Directory.EnumerateDirectories(collections))
                    if (Directory.GetLastWriteTime(d) is var t && t > modified) modified = t;
            return new(root, name, collectionCount, Count(collections, "*" + WorkspaceStore.RequestExt, SearchOption.AllDirectories),
                Count(environments, "*" + WorkspaceStore.EnvExt, SearchOption.TopDirectoryOnly), modified, isOpen, shared, IsMissing: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return new(root, name, 0, 0, 0, null, isOpen, shared, IsMissing: true);
        }
    }

    static string Plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n} {word}s";

    static string Ago(TimeSpan t) => t.TotalMinutes < 1 ? "just now"
        : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min ago"
        : t.TotalDays < 1 ? $"{(int)t.TotalHours} h ago"
        : t.TotalDays < 2 ? "yesterday"
        : t.TotalDays < 30 ? $"{(int)t.TotalDays} days ago"
        : $"on {DateTime.Now - t:d}";
}
