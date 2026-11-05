using System.Runtime.CompilerServices;

namespace PostFree.Desktop.Tests;

static class TestAppData
{
    /// <summary>Settings, layout and session writes from window tests go to a throwaway folder under the repo's artifacts, never the user's app data.</summary>
    [ModuleInitializer]
    internal static void Redirect()
    {
        var dir = Path.Combine(DevPaths.Artifacts ?? Path.GetTempPath(), "postfree-avalonia-tests", Environment.ProcessId.ToString());
        Environment.SetEnvironmentVariable("POSTFREE_APPDATA", dir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { } // best effort: a file may still be open
            catch (UnauthorizedAccessException) { }
        };
    }
}
