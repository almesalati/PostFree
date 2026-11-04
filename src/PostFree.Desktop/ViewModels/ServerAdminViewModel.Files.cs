using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Server;

namespace PostFree.Desktop.ViewModels;

public sealed class AdminFileRow(AdminFileEntryDto dto)
{
    public AdminFileEntryDto Dto => dto;
    public string Name => dto.Name;
    public string Path => dto.Path;
    public bool IsDirectory => dto.Kind == AdminFileKind.Directory;
    public bool IsFile => dto.Kind == AdminFileKind.File;
    public bool IsLink => dto.Kind == AdminFileKind.Link;
    public string Workspace => dto.Workspace ?? "";
    public string SizeText => IsFile ? ServerAdminViewModel.FormatBytes(dto.Size) : IsLink ? "link" : "";
    public string ModifiedText => dto.Modified == DateTimeOffset.MinValue ? "" : dto.Modified.ToLocalTime().ToString("g");
}

/// <summary>A breadcrumb segment of the Files section; <see cref="Path"/> "" is the data root.</summary>
public sealed record AdminCrumb(string Name, string Path);

/// <summary>Files section: read-only browsing of the server's data root, a text preview (built off the UI thread) and download.</summary>
public sealed partial class ServerAdminViewModel
{
    int _previewSeq;

    public AdminSectionState FilesState { get; } = new();
    public AdminSectionState PreviewState { get; } = new();
    public ObservableCollection<AdminFileRow> FileEntries { get; } = [];
    public ObservableCollection<AdminCrumb> Crumbs { get; } = [new("Data", "")];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FolderUpCommand))]
    public partial string FilesPath { get; private set; } = "";

    [ObservableProperty] public partial string FilesNote { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedFile))]
    [NotifyCanExecuteChangedFor(nameof(DownloadFileCommand))]
    public partial AdminFileRow? SelectedFile { get; set; }

    public bool HasSelectedFile => SelectedFile?.IsFile == true;

    [ObservableProperty] public partial TextDocument? PreviewDocument { get; private set; }
    [ObservableProperty] public partial string PreviewSyntax { get; private set; } = "";
    [ObservableProperty] public partial string PreviewInfo { get; private set; } = "";
    [ObservableProperty] public partial string PreviewNote { get; private set; } = "";

    partial void OnSelectedFileChanged(AdminFileRow? value)
    {
        ++_previewSeq;
        (PreviewDocument, PreviewInfo, PreviewNote, PreviewState.Error) = (null, "", "", "");
        if (value?.IsFile == true) _ = LoadPreviewAsync(value);
    }

    Task LoadFolderAsync(string path) => RunAsync(FilesState, async () =>
    {
        var dir = await Client.AdminListFilesAsync(path);
        FilesPath = dir.Path;
        Crumbs.Clear();
        Crumbs.Add(new("Data", ""));
        var segments = dir.Path.Length == 0 ? [] : dir.Path.Split('/');
        for (var i = 0; i < segments.Length; i++) Crumbs.Add(new(segments[i], string.Join('/', segments[..(i + 1)])));
        SelectedFile = null;
        FileEntries.Clear();
        foreach (var e in dir.Entries) FileEntries.Add(new(e));
        FilesNote = string.Join("  ", new[]
        {
            dir.Workspace is { } ws ? $"Workspace \"{ws}\"" : "",
            dir.Truncated ? $"Showing the first {dir.Entries.Count:N0} entries." : "",
            dir.Path.Length == 0 ? "Workspace repos and their server-side mirrors. Config and key files are never shown." : "",
        }.Where(s => s.Length > 0));
    });

    /// <summary>A breadcrumb, or a folder row (double-click / Enter); files load their preview on selection.</summary>
    [RelayCommand]
    Task OpenFolder(string? path) => path is null ? Task.CompletedTask : LoadFolderAsync(path);

    [RelayCommand]
    Task OpenEntry(AdminFileRow? row) => row is { IsDirectory: true } ? LoadFolderAsync(row.Path) : Task.CompletedTask;

    bool CanGoUp() => FilesPath.Length > 0;

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    Task FolderUp() => LoadFolderAsync(FilesPath.Contains('/') ? FilesPath[..FilesPath.LastIndexOf('/')] : "");

    async Task LoadPreviewAsync(AdminFileRow row)
    {
        var seq = _previewSeq;
        await RunAsync(PreviewState, async () =>
        {
            var content = await Client.AdminFileContentAsync(row.Path);
            if (seq != _previewSeq) return;
            PreviewInfo = $"{FormatBytes(content.Size)}, modified {content.Modified.ToLocalTime():g}";
            PreviewNote = content.Note ?? (content.Truncated ? "Only the start of the file is shown; download it for the rest." : "");
            if (content.Text is not { } text) return;
            var ui = Thread.CurrentThread;
            var doc = await Task.Run(() =>
            {
                var d = new TextDocument(text);
                d.SetOwnerThread(ui);
                return d;
            });
            if (seq != _previewSeq) return;
            PreviewSyntax = System.IO.Path.GetExtension(row.Name).ToLowerInvariant() switch
            {
                ".json" => "Json",
                ".xml" or ".config" or ".csproj" or ".props" => "XML",
                _ => "",
            };
            PreviewDocument = doc;
        });
    }

    /// <summary>Saves the selected file where the admin picks; streamed to disk off the UI thread.</summary>
    [RelayCommand(CanExecute = nameof(HasSelectedFile))]
    async Task DownloadFile()
    {
        if (SelectedFile is not { } row || await Ui.PickSaveFileAsync("Download from the server", row.Name) is not { } target) return;
        var client = Client;
        try
        {
            await RunAsync(PreviewState, () => Task.Run(async () =>
            {
                await using var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await client.AdminDownloadFileAsync(row.Path, file);
            }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PreviewState.Error = $"Couldn't save: {ex.Message}";
        }
    }
}
