using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PostFree.Core.Tests;

/// <summary>Publishes a host with the app's publish settings and runs the plugin path in it, including a real process crash during activation.
/// Slow and needs the runtime packs, so explicit. Run: dotnet test --project tests/PostFree.Core.Tests -- --explicit only --filter-class *PluginSingleFileTests
/// The publish goes under artifacts/, which is git-ignored.</summary>
public sealed class PluginSingleFileTests
{
    static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "PostFree.slnx"))) directory = directory.Parent;
        return directory.FullName;
    }

    static (int ExitCode, string Output) Run(string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        var text = output.ToString();
        Console.WriteLine(text);
        TestContext.Current.TestOutputHelper?.WriteLine(text);
        return (process.ExitCode, text);
    }

    [Fact(Explicit = true)]
    public void The_plugin_path_works_in_a_single_file_publish()
    {
        var repo = RepoRoot();
        var artifacts = Path.Combine(repo, "artifacts", "plugin-probe");
        if (Directory.Exists(artifacts)) Directory.Delete(artifacts, recursive: true);
        var publish = Path.Combine(artifacts, "publish");
        var (published, publishLog) = Run("dotnet", "publish", Path.Combine(repo, "tests", "PostFree.Plugins.SingleFileProbe"), "-c", "Release", "-r", RuntimeInformation.RuntimeIdentifier, "-o", publish);
        Assert.True(published == 0, publishLog);

        var files = Directory.GetFiles(publish).Select(Path.GetFileName).Where(f => !f!.EndsWith(".pdb", StringComparison.Ordinal)).ToList();
        var probe = Path.Combine(publish, OperatingSystem.IsWindows() ? "PostFree.Plugins.SingleFileProbe.exe" : "PostFree.Plugins.SingleFileProbe");
        Assert.Contains(Path.GetFileName(probe), files);
        Assert.DoesNotContain("PostFree.Core.dll", files);
        Assert.DoesNotContain("PostFree.Plugins.Abstractions.dll", files);

        var packages = Path.Combine(artifacts, "packages");
        Directory.CreateDirectory(packages);

        var good = PluginTestKit.RealPackage(packages, PluginTestKit.Manifest(id: "com.example.probe", contributions: PluginTestKit.AllContributions));
        var (verified, verifyLog) = Run(probe, "verify", Path.Combine(artifacts, "verify-root"), good);
        Assert.True(verified == 0, verifyLog);
        Assert.Contains("ALL CHECKS PASSED", verifyLog, StringComparison.Ordinal);

        var crashRoot = Path.Combine(artifacts, "crash-root");
        var crashing = PluginTestKit.RealPackage(packages, PluginTestKit.Manifest(id: "com.example.crash", entryType: "CrashingPlugin"));
        var (crashed, crashLog) = Run(probe, "crash", crashRoot, crashing);
        Assert.True(crashed != 0, crashLog);
        Assert.DoesNotContain("should have died", crashLog, StringComparison.Ordinal);
        Assert.Contains("activatingPid", File.ReadAllText(Path.Combine(crashRoot, "state.json")), StringComparison.Ordinal);

        var (recovered, recoverLog) = Run(probe, "after-crash", crashRoot);
        Assert.True(recovered == 0, recoverLog);
    }
}
