using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PostFree.Core.Plugins;

namespace PostFree.Core.Tests;

/// <summary>The dotnet new template. The commands a newcomer types are explicit, because they restore and build:
/// dotnet test --project tests/PostFree.Core.Tests -- --explicit only --filter-class *PluginTemplateTests</summary>
public sealed class PluginTemplateTests
{
    static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "PostFree.slnx"))) directory = directory.Parent;
        return directory.FullName;
    }

    static string Content(string file) => File.ReadAllText(Path.Combine(RepoRoot(), "templates", "PostFree.Plugin.Templates", "content", "postfree-plugin", file));

    static string SdkVersion() => Regex.Match(File.ReadAllText(Path.Combine(RepoRoot(), "Directory.Build.props")), "<PluginSdkVersion>([^<]+)<").Groups[1].Value;

    static string ReferencedVersion(string project, string package) =>
        Regex.Match(project, $"""PackageReference Include="{Regex.Escape(package)}" Version="([^"]+)" """.TrimEnd()).Groups[1].Value;

    /// <summary>The project a template generates has no Directory.Packages.props to keep it in step, and asks for the contract it carries.</summary>
    [Fact]
    public void The_project_asks_for_the_versions_this_repository_has()
    {
        var project = Content("PostFreePluginTemplate.csproj");
        Assert.StartsWith(PostFree.Plugins.PluginApi.Version + ".", SdkVersion(), StringComparison.Ordinal);
        Assert.Equal(SdkVersion(), ReferencedVersion(project, "PostFree.Plugins.Abstractions"));

        var packages = File.ReadAllText(Path.Combine(RepoRoot(), "Directory.Packages.props"));
        Assert.Equal(Regex.Match(packages, """PackageVersion Include="Avalonia" Version="([^"]+)" """.TrimEnd()).Groups[1].Value, ReferencedVersion(project, "Avalonia"));
    }

    [Fact]
    public void The_manifest_declares_the_contract_this_repository_has() =>
        Assert.Contains($"\"apiVersion\": \"{PostFree.Plugins.PluginApi.Version}\"", Content("plugin.json"), StringComparison.Ordinal);

    static (int ExitCode, string Output) Run(string workingDirectory, Dictionary<string, string> environment, string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workingDirectory };
        foreach (var (key, value) in environment) info.Environment[key] = value;
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        TestContext.Current.TestOutputHelper?.WriteLine(output.ToString());
        return (process.ExitCode, output.ToString());
    }

    /// <summary>The documented commands, except that everything stays under artifacts/: the template in a hive of its own, the tool in a folder, and files that stop the repository's build settings applying.</summary>
    [Fact(Explicit = true)]
    public async Task The_commands_a_newcomer_types_give_a_plugin_the_app_installs()
    {
        var repo = RepoRoot();
        var ct = TestContext.Current.CancellationToken;
        var check = Path.Combine(repo, "artifacts", "plugin-template-check");
        if (Directory.Exists(check)) Directory.Delete(check, recursive: true);
        var work = Path.Combine(check, "work");
        Directory.CreateDirectory(work);
        foreach (var file in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
            await File.WriteAllTextAsync(Path.Combine(work, file), "<Project />", ct);
        // No build node or Avalonia's telemetry process stays behind holding files open in this package folder, which would stop the next run deleting it.
        Dictionary<string, string> environment = new()
        {
            ["NUGET_PACKAGES"] = Path.Combine(check, "nuget"),
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
            ["AVALONIA_TELEMETRY_OPTOUT"] = "1",
        };
        var hive = Path.Combine(check, "hive");
        var packages = Path.Combine(repo, "artifacts", "packages");

        void Step(string directory, string file, params string[] arguments)
        {
            var (exit, output) = Run(directory, environment, file, arguments);
            Assert.True(exit == 0, $"{file} {string.Join(' ', arguments)}\n{output}");
        }

        Step(repo, "dotnet", "pack", "templates/PostFree.Plugin.Templates");
        Step(repo, "dotnet", "pack", "src/PostFree.Plugins.Tool");
        Step(work, "dotnet", "new", "install", Path.Combine(packages, $"PostFree.Plugin.Templates.{SdkVersion()}.nupkg"), "--debug:custom-hive", hive);
        Step(work, "dotnet", "tool", "install", "PostFree.Plugins.Tool", "--add-source", packages, "--tool-path", Path.Combine(check, "tools"));
        Step(work, "dotnet", "new", "postfree-plugin", "-n", "Example.Hello", "--id", "com.example.hello", "--display-name", "Hello", "--debug:custom-hive", hive);
        var project = Path.Combine(work, "Example.Hello");
        Step(project, "dotnet", "build");

        var package = Path.Combine(project, "bin", "package", "com.example.hello-1.0.0.pfplugin");

        // dotnet run hands the build folder to the app. The .NET host stands in for it: what matters is the command line it gets.
        var (_, ran) = Run(project, new(environment) { ["POSTFREE_APP"] = Environment.ProcessPath! }, "dotnet", "msbuild", "-t:ComputeRunArguments", "-getProperty:RunCommand", "-getProperty:RunArguments");
        Assert.Contains("--plugin-dev", ran, StringComparison.Ordinal);
        var (missing, message) = Run(project, new(environment) { ["POSTFREE_APP"] = "nowhere" }, "dotnet", "run");
        Assert.NotEqual(0, missing);
        Assert.Contains("PostFree was not found", message, StringComparison.Ordinal);

        // A manifest the app would refuse fails the build, with its words.
        var manifest = Path.Combine(project, "plugin.json");
        var good = await File.ReadAllTextAsync(manifest, ct);
        await File.WriteAllTextAsync(manifest, good.Replace("\"com.example.hello\"", "\"Bad Id\"", StringComparison.Ordinal), ct);
        var (bad, errors) = Run(project, environment, "dotnet", "build");
        Assert.NotEqual(0, bad);
        Assert.Contains("error : error: id:", errors, StringComparison.Ordinal);
        await File.WriteAllTextAsync(manifest, good, ct);
        Step(project, "dotnet", "build");
        Step(project, Path.Combine(check, "tools", "postfree-plugin"), "validate", package, "--strict");
        var inspection = await PluginPackage.InspectAsync(package, ct: ct);
        Assert.True(inspection.IsValid, string.Join("; ", inspection.Errors));
        Assert.Equal("Hello", inspection.Manifest!.Name);
        Assert.Equal("com.example.hello", inspection.Manifest.Id);

        var catalog = new PluginCatalog(Path.Combine(check, "root"));
        Assert.True((await catalog.InstallAsync(package, ct)).IsValid);
        var bridge = new RecordingBridge();
        var runtime = new PluginRuntime(catalog, await catalog.StartupAsync(ct: ct), bridge);
        var activation = await runtime.ActivateAsync("com.example.hello", ct);
        Assert.True(activation.Succeeded, activation.Fault);
        Assert.Empty(activation.Errors);
        await activation.Commands["say-hello"](ct);
        Assert.Contains("com.example.hello: Success: Hello from Hello", bridge.Notices);
    }
}
