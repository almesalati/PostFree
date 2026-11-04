using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A remote text file in the code editor (Files → Edit). Opening reads it over its own SFTP session (refused over
/// <see cref="RemoteText.MaxSize"/> or when it looks binary, unless the user insists on the size). Save writes it back atomically
/// (a temporary file renamed over it) only if it is still the version that was opened: otherwise the tab shows the diff between
/// that version and the one on the host now, with Overwrite and Reload.
/// </summary>
public sealed partial class RemoteFileTabViewModel : TabViewModel
{
    readonly Func<CancellationToken, Task<IRemoteFiles>> _connect;
    readonly CancellationTokenSource _closing = new();
    IRemoteFiles? _files;
    RemoteEntry? _opened;
    string _openedText = "";
    bool _bom;

    public RemoteFileTabViewModel(WorkspaceViewModel owner, string hostName, Guid hostId, string path, Func<CancellationToken, Task<IRemoteFiles>> connect) : base(owner)
    {
        (HostName, HostId, Path, _connect) = (hostName, hostId, path, connect);
        Title = RemotePath.Name(path);
        Syntax = SyntaxOf(path);
        Loading = LoadAsync(allowLarge: false);
    }

    public string HostName { get; }
    public Guid HostId { get; }
    public string Path { get; }
    public string Location => $"{HostName}:{Path}";
    public string Syntax { get; }

    /// <summary>The first read (tests wait on it).</summary>
    public Task Loading { get; private set; }

    [ObservableProperty] public partial string Code { get; set; } = "";
    [ObservableProperty] public partial bool IsLoaded { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    /// <summary>Why the file isn't shown (too large, binary, an error); null once it is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string? Problem { get; private set; }
    public bool HasProblem => Problem is not null;
    /// <summary>The problem is the size: Open anyway is offered.</summary>
    [ObservableProperty] public partial bool CanOpenAnyway { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";

    /// <summary>The file changed on the host since it was opened: the diff (opened → now), shown with Overwrite and Reload.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConflict))]
    public partial DiffViewModel? Conflict { get; private set; }
    public bool HasConflict => Conflict is not null;

    /// <summary>The editor's mode for the file's extension (AvaloniaEdit's names; "" is plain text).</summary>
    public static string SyntaxOf(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".json" => "Json",
        ".xml" or ".config" or ".csproj" or ".props" or ".xaml" or ".svg" or ".plist" => "XML",
        ".js" or ".mjs" or ".cjs" or ".ts" => "JavaScript",
        ".sql" => "TSQL",
        ".py" => "Python",
        ".html" or ".htm" => "HTML",
        ".css" => "CSS",
        ".md" => "MarkDown",
        ".ps1" or ".psm1" => "PowerShell",
        ".cs" => "C#",
        ".java" => "Java",
        ".c" or ".h" or ".cpp" or ".hpp" or ".cc" => "C++",
        ".php" => "PHP",
        ".diff" or ".patch" => "Patch",
        _ => "",
    };

    async Task<IRemoteFiles> FilesAsync() => _files ??= await _connect(_closing.Token);

    async Task LoadAsync(bool allowLarge)
    {
        IsBusy = true;
        Problem = null;
        CanOpenAnyway = false;
        try
        {
            var files = await FilesAsync();
            var (entry, data) = await Task.Run(async () =>
            {
                var e = await files.StatAsync(Path, _closing.Token) ?? throw new FileNotFoundException($"{Path} doesn't exist.");
                if (e.Size > RemoteText.MaxSize && !allowLarge) return (e, (byte[]?)null);
                using var buffer = new MemoryStream();
                await files.DownloadAsync(Path, buffer, null, _closing.Token);
                return (e, buffer.ToArray());
            });
            if (data is null)
            {
                Problem = $"{RemotePath.Name(Path)} is {Core.Sql.SqlTypes.Size(entry.Size)}: files over {Core.Sql.SqlTypes.Size(RemoteText.MaxSize)} open slowly in the editor. Download it instead, or open it anyway.";
                CanOpenAnyway = true;
                return;
            }
            if (RemoteText.LooksBinary(data))
            {
                Problem = $"{RemotePath.Name(Path)} looks like a binary file (it holds NUL bytes): it isn't opened as text. Download it instead.";
                return;
            }
            var (text, bom) = await Task.Run(() => RemoteText.Decode(data));
            (_opened, _openedText, _bom) = (entry, text, bom);
            LoadFields(text);
            IsDirty = false;
            Conflict = null;
            IsLoaded = true;
            Status = $"{Core.Sql.SqlTypes.Size(entry.Size)} · modified {entry.ModifiedUtc.ToLocalTime():g}";
        }
        catch (Exception ex) when (RemoteText.IsFileError(ex) || ex is InvalidOperationException)
        {
            Problem = $"Couldn't open {Location}: {SshConnections.Describe(ex)}";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand] Task OpenAnyway() => Loading = LoadAsync(allowLarge: true);

    /// <summary>Discards the edits and reads the file again.</summary>
    [RelayCommand] Task ReloadFile() => Loading = LoadAsync(allowLarge: true);

    [RelayCommand] Task Overwrite() => SaveAsync(force: true);

    [RelayCommand] void KeepEditing() => Conflict = null;

    [RelayCommand] Task CopyLocation() => Ui.CopyTextAsync(Path);

    protected override void SaveCore() => _ = SaveAsync(force: false);

    public override Task<bool> SaveForCloseAsync() => SaveAsync(force: false);

    /// <summary>
    /// Writes the editor's text back if the file is still the version opened (or <paramref name="force"/>); true when written. A
    /// changed file leaves the tab dirty with <see cref="Conflict"/> set.
    /// </summary>
    public async Task<bool> SaveAsync(bool force)
    {
        if (!IsLoaded || _opened is not { } opened) return false;
        IsBusy = true;
        var (text, bom, openedText) = (Code, _bom, _openedText);
        try
        {
            var files = await FilesAsync();
            var (saved, current) = await Task.Run(async () =>
            {
                var now = await files.StatAsync(Path, _closing.Token);
                if (!force && RemoteText.Changed(opened.Stamp, now))
                {
                    string? theirs = null;
                    if (now is { Size: <= RemoteText.MaxSize })
                    {
                        using var buffer = new MemoryStream();
                        await files.DownloadAsync(Path, buffer, null, _closing.Token);
                        theirs = RemoteText.Decode(buffer.ToArray()).Text;
                    }
                    return ((RemoteEntry?)null, DiffViewModel.Build(openedText, theirs));
                }
                return (await RemoteText.WriteAtomicAsync(files, Path, RemoteText.Encode(text, bom), now?.Mode ?? opened.Mode, _closing.Token), (DiffViewModel?)null);
            });
            if (saved is null)
            {
                Conflict = current;
                IsDirty = true; // Save cleared it before this finished
                Status = $"{RemotePath.Name(Path)} changed on {HostName} since you opened it.";
                return false;
            }
            (_opened, _openedText) = (saved, text);
            Conflict = null;
            if (Code == text) IsDirty = false;
            Status = $"Saved to {HostName} · {Core.Sql.SqlTypes.Size(saved.Size)}";
            return true;
        }
        catch (Exception ex) when (RemoteText.IsFileError(ex) || ex is InvalidOperationException)
        {
            IsDirty = true;
            Status = $"Not saved: {SshConnections.Describe(ex)}";
            _ = Ui.AlertAsync("Save", $"{Location} wasn't saved: {SshConnections.Describe(ex)}");
            return false;
        }
        finally { IsBusy = false; }
    }

    public override void OnClosed()
    {
        _closing.Cancel();
        if (_files is { } files) _ = Task.Run(files.Dispose);
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => name == nameof(Code);
    protected override object SnapshotModel() => Code;
    protected override void Fill(object source) => Code = (string)source;
    protected override object ParseDraft(string json) => System.Text.Json.JsonSerializer.Deserialize<string>(json) ?? "";
}
