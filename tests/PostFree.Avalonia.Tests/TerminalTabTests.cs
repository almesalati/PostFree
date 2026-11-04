using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Storage;
using PostFree.Core.Terminal;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(TerminalTabTests), DisableParallelization = true)]
public sealed class TerminalTabTestsCollection;

/// <summary>A terminal tab on a scripted connection: output drawn row by row, keys and text sent, the title, select and copy, exit and
/// Restart; and a flood of output that must not stall the UI thread.</summary>
[Collection(nameof(TerminalTabTests))] // the static AppSettings.Current and main windows
public sealed class TerminalTabTests
{
    /// <summary>A shell the test drives: <see cref="Output"/> is what it prints, <see cref="Written"/> what it was sent.</summary>
    sealed class ScriptedConnection(TerminalSize size) : ITerminalConnection
    {
        readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        readonly TaskCompletionSource<int?> _exit = new();
        readonly StringBuilder _written = new();
        byte[]? _pending;
        int _offset;

        public TerminalSize Size { get; private set; } = size;
        public bool Disposed { get; private set; }
        public Task<int?> Completion => _exit.Task;

        public string Written
        {
            get { lock (_written) return _written.ToString(); }
        }

        public void Output(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
        public void Output(byte[] data) => _output.Writer.TryWrite(data);

        public void Exit(int code)
        {
            _exit.TrySetResult(code);
            _output.Writer.TryComplete();
        }

        public int Read(Span<byte> buffer)
        {
            if (_pending is null || _offset >= _pending.Length)
            {
                if (!_output.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult() || !_output.Reader.TryRead(out _pending)) return 0;
                _offset = 0;
            }
            var n = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsSpan(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            lock (_written) _written.Append(Encoding.UTF8.GetString(data));
        }

        public void Resize(int columns, int rows) => Size = new(columns, rows);

        public void Dispose()
        {
            Disposed = true;
            _output.Writer.TryComplete();
        }
    }

    static async Task Settle(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task Until(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Waited for " + what);
            await Settle(1);
            await Task.Delay(5);
        }
    }

    static async Task<(MainWindow Window, WorkspaceViewModel Ws, string Root)> Open()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-terminal-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Terminal");
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1200, Height = 800 };
        window.Show();
        await Settle();
        await main.OpenRecentCommand.ExecuteAsync(root);
        await Settle(4);
        return (window, main.Workspace!, root);
    }

    static void Close(MainWindow window, string root)
    {
        window.Close();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static string RowText(TerminalTabViewModel tab, int y)
    {
        var session = tab.Session!;
        lock (session.Sync) return session.Emulator.LineText(session.Emulator.Buffer[y]).TrimEnd();
    }

    [Fact]
    public Task Terminal_tab_draws_output_takes_keys_and_restarts() => Sta.Run(async () =>
    {
        var (window, ws, root) = await Open();
        ScriptedConnection? shell = null;
        var starts = 0;
        var tab = ws.OpenTerminal("Scripted", size =>
        {
            Interlocked.Increment(ref starts);
            return shell = new ScriptedConnection(size);
        });
        await Until(() => tab.Session is not null && shell is not null, "the shell to start");
        var view = window.GetVisualDescendants().OfType<TerminalView>().Single();
        Assert.True(view.Columns > 20 && view.VisibleRows > 5, $"grid {view.Columns}x{view.VisibleRows}");
        Assert.Equal(new TerminalSize(view.Columns, view.VisibleRows), shell!.Size); // started at the view's size

        shell.Output("hello \e[1;31mred\e[0m world\r\n$ ");
        await Until(() => view.FramesApplied > 0 && tab.Session!.BytesRead > 0 && RowText(tab, 0) == "hello red world", "the output");
        await Settle();
        var rows = view.GetVisualChildren().OfType<TerminalView.RowVisual>().ToList();
        Assert.Equal(view.VisibleRows, rows.Count);
        Assert.Equal(3, rows[0].RunCount); // "hello", "red" (bold red), "world"

        // Only the row that changed is rebuilt.
        var built = view.RowsBuilt;
        var frames = view.FramesApplied;
        shell.Output("x");
        await Until(() => view.FramesApplied > frames && RowText(tab, 1) == "$ x", "the next frame");
        Assert.Equal(built + 1, view.RowsBuilt);

        view.Focus();
        window.KeyTextInput("ls");
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.B, RawInputModifiers.Alt);
        await Until(() => shell.Written == "ls\r\x03\e[A\eb", $"the keys (sent: {shell.Written.Replace("\e", "\\e")})");

        shell.Output("\e]0;build server\a");
        await Until(() => tab.Title == "build server", "the title");

        view.SelectAll();
        Assert.Contains("hello red world", view.SelectedText());

        shell.Exit(2);
        await Until(() => tab.HasExited, "the exit");
        Assert.Equal("The process exited with code 2.", tab.ExitMessage);
        await Settle();
        Assert.Contains(window.GetVisualDescendants().OfType<FAInfoBar>(), b => b.IsOpen && b.IsEffectivelyVisible && b.Message == tab.ExitMessage);

        var first = shell;
        tab.RestartCommand.Execute(null);
        await Until(() => starts == 2 && tab.Session is not null && !tab.HasExited, "the restart");
        Assert.True(first.Disposed);
        Assert.Equal("Scripted", tab.Title);

        await tab.CloseCommand.ExecuteAsync(null);
        Assert.DoesNotContain(tab, ws.Tabs);
        Assert.True(shell.Disposed);
        Close(window, root);
    });

    [Fact]
    public Task A_flood_of_output_does_not_stall_the_ui() => Sta.Run(async () =>
    {
        var (window, ws, root) = await Open();
        ScriptedConnection? shell = null;
        var tab = ws.OpenTerminal("Flood", size => shell = new ScriptedConnection(size));
        await Until(() => tab.Session is not null && shell is not null, "the shell to start");
        var view = window.GetVisualDescendants().OfType<TerminalView>().Single();

        // About 5 MB in 64 KB chunks, written from the pool while the UI keeps rendering frames: `cat` of a big coloured log.
        var line = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 3).Select(i => $"\e[3{i + 1}m{i:D4} coloured output line, the kind a build prints \e[0m")) + "\r\n");
        var chunk = Enumerable.Repeat(line, 64 * 1024 / line.Length).SelectMany(b => b).ToArray();
        var total = 0L;
        var feeding = Task.Run(() =>
        {
            for (var i = 0; i < 80; i++)
            {
                shell!.Output(chunk);
                total += chunk.Length;
            }
            shell!.Output("\r\nTHE END");
        }, TestContext.Current.CancellationToken);
        var worstStep = 0.0;
        var sw = Stopwatch.StartNew();
        while (!(feeding.IsCompleted && RowText(tab, view.VisibleRows - 1) == "THE END"))
        {
            var t = Stopwatch.GetTimestamp();
            await Settle(1);
            worstStep = Math.Max(worstStep, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            if (sw.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("The flood didn't finish");
        }
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"PERF terminal flood {total / 1048576.0:0.0} MB: {sw.ElapsedMilliseconds} ms, {view.FramesApplied} frames, worst frame {view.WorstFrameMs:0.0} ms, worst UI step {worstStep:0.0} ms");
        Assert.True(view.WorstFrameMs < 50, $"a frame took {view.WorstFrameMs:0.0} ms");
        Assert.True(view.FramesApplied < 2000, "output is coalesced into frames, not drawn per chunk");
        await tab.CloseCommand.ExecuteAsync(null);
        Close(window, root);
    });
}
