using System.Windows.Threading;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Runs a test body on a fresh STA thread with a running WPF Dispatcher (what the view-models expect).</summary>
static class Sta
{
    public static Task Run(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            // An async void handler that throws would otherwise end the thread silently.
            dispatcher.UnhandledException += (_, e) =>
            {
                e.Handled = true;
                done.TrySetException(e.Exception);
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            };
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await body();
                    done.TrySetResult();
                }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    /// <summary>Lets queued dispatcher work (bindings, posted continuations) run.</summary>
    public static async Task Idle(int ms = 0)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (ms > 0) await Task.Delay(ms);
    }
}

/// <summary>A small throwaway workspace on disk: one collection "C" with folder "F" holding requests "A" and "B".</summary>
sealed class TempWorkspace : IDisposable
{
    public TempWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), "pf-desktop-tests", Guid.NewGuid().ToString("N"));
        var ws = WorkspaceStore.Create(Root, "Test");
        var store = new WorkspaceStore(Root);
        var c = store.CreateCollection(ws, "C");
        var f = store.CreateFolder(c, "F");
        store.CreateRequest(f, "A");
        store.CreateRequest(f, "B");
    }

    public string Root { get; }

    public WorkspaceViewModel Open() => new(WorkspaceViewModel.Load(Root));

    public static string Rel(WorkspaceViewModel ws, string fullPath) => Path.GetRelativePath(ws.Workspace.Root, fullPath).Replace('\\', '/');

    public void Dispose()
    {
        try { DeleteTree(Root); }
        catch (IOException) { /* temp dir: best effort */ }
        catch (UnauthorizedAccessException) { /* git pack files can stay locked briefly */ }
    }

    /// <summary>Directory.Delete fails on git's read-only object files.</summary>
    public static void DeleteTree(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(dir, recursive: true);
    }
}
