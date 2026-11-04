using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Terminal;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A terminal tab (<see cref="WorkspaceViewModel.OpenTerminal"/>): a <see cref="TerminalSession"/> over the connection its factory
/// makes, a local shell or a remote one. The shell starts once the view knows its grid size, off the UI thread; when it ends the
/// tab keeps its output and shows the exit status with Restart. Not restored with the session.
/// </summary>
public sealed partial class TerminalTabViewModel : TabViewModel
{
    readonly Func<TerminalSize, ITerminalConnection> _connect;
    readonly int _scrollback;
    TerminalSize _size;
    bool _starting, _closed;

    public TerminalTabViewModel(WorkspaceViewModel owner, string name, Func<TerminalSize, ITerminalConnection> connect, int scrollback = 10_000) : base(owner)
    {
        (Name, Title, _connect, _scrollback) = (name, name, connect, scrollback);
    }

    /// <summary>The shell or host name; the tab title when the program sets none.</summary>
    public string Name { get; }

    [ObservableProperty] public partial TerminalSession? Session { get; private set; }

    /// <summary>Why the terminal stopped ("Exited with code 0", a start failure); null while it runs.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExited))]
    public partial string? ExitMessage { get; private set; }

    public bool HasExited => ExitMessage is not null;

    /// <summary>The view's grid in cells: the first call starts the shell at that size, later ones resize it.</summary>
    public void SetSize(int columns, int rows)
    {
        _size = new(columns, rows);
        if (Session is { } session) session.Resize(columns, rows);
        else if (!_starting && ExitMessage is null) _ = StartAsync();
    }

    async Task StartAsync()
    {
        if (_size.Columns <= 0) return;
        _starting = true;
        var size = _size;
        try
        {
            var connection = await Task.Run(() => _connect(size));
            if (_closed)
            {
                connection.Dispose();
                return;
            }
            var session = new TerminalSession(connection, size, _scrollback);
            session.Emulator.TitleChanged = title => Ui.Post(() => Title = title.Length > 0 ? title : Name);
            session.Exited += code => Ui.Post(() =>
            {
                if (Session == session)
                    ExitMessage = code is { } c ? $"The process exited with code {c}."
                        : connection is Core.Ssh.SshShellConnection { EndMessage: { } why } ? why : "The connection closed.";
            });
            Session = session;
            session.Start();
            if (_size != size) session.Resize(_size.Columns, _size.Rows); // resized while starting
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ExitMessage = $"Couldn't start {Name}: {e.Message}";
        }
        finally
        {
            _starting = false;
        }
    }

    /// <summary>Starts the shell again (after it ended, or to replace it), keeping the tab.</summary>
    [RelayCommand]
    void Restart()
    {
        if (_starting) return;
        Session?.Dispose();
        Session = null;
        ExitMessage = null;
        Title = Name;
        _ = StartAsync();
    }

    public override void OnClosed()
    {
        _closed = true;
        Session?.Dispose();
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();
}
