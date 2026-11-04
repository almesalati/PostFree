using System.Diagnostics;
using System.Text;

namespace PostFree.Core.Terminal;

/// <summary>A shell the terminal can start: a display name, the executable and its arguments.</summary>
public sealed record ShellProfile(string Name, string Command, string[] Args);

/// <summary>Terminal app settings: the default shell (by profile name), shells added by hand, history length and text size.</summary>
public sealed class TerminalSettings
{
    /// <summary>The profile "New terminal" starts; empty = the first one found. Set by picking a shell.</summary>
    public string DefaultProfile { get; set; } = "";

    /// <summary>Extra shells (edited in settings.json), listed before the detected ones.</summary>
    public List<ShellProfile> Profiles { get; set; } = [];

    /// <summary>Lines kept above the screen per terminal.</summary>
    public int Scrollback { get; set; } = 10_000;

    /// <summary>Terminal text size; 0 = the code editor's. Ctrl+wheel and Ctrl+= / Ctrl+- in a terminal change it.</summary>
    public double FontSize { get; set; }
}

/// <summary>The shells installed here: PowerShell 7, Windows PowerShell, Command Prompt, Git Bash and WSL distributions on Windows; $SHELL, bash, zsh and fish elsewhere.</summary>
public static class ShellProfiles
{
    /// <summary>Probes the file system (and runs <c>wsl.exe -l -q</c> on Windows): call it off the UI thread.</summary>
    public static IReadOnlyList<ShellProfile> Detect() => OperatingSystem.IsWindows() ? DetectWindows() : DetectUnix();

    /// <summary><paramref name="custom"/> first, then the detected ones whose names aren't taken.</summary>
    public static IReadOnlyList<ShellProfile> Merge(IEnumerable<ShellProfile> custom, IEnumerable<ShellProfile> detected)
    {
        List<ShellProfile> all = [.. custom.Where(p => p.Name.Length > 0 && p.Command.Length > 0)];
        foreach (var p in detected)
            if (!all.Any(a => string.Equals(a.Name, p.Name, StringComparison.OrdinalIgnoreCase))) all.Add(p);
        return all;
    }

    /// <summary>The profile named <paramref name="name"/>, else the first one; null for an empty list.</summary>
    public static ShellProfile? Pick(IReadOnlyList<ShellProfile> profiles, string? name) =>
        profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) ?? profiles.FirstOrDefault();

    static List<ShellProfile> DetectWindows()
    {
        List<ShellProfile> found = [];
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if ((FindOnPath("pwsh.exe") ?? Existing(Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe"))) is { } pwsh)
            found.Add(new("PowerShell", pwsh, ["-NoLogo"]));
        if (Existing(Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe")) is { } powershell)
            found.Add(new("Windows PowerShell", powershell, ["-NoLogo"]));
        if ((Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } spec && File.Exists(spec) ? spec : Existing(Path.Combine(system, "cmd.exe"))) is { } cmd)
            found.Add(new("Command Prompt", cmd, []));
        if ((Existing(Path.Combine(programFiles, "Git", "bin", "bash.exe")) ?? Existing(Path.Combine(local, "Programs", "Git", "bin", "bash.exe"))) is { } bash)
            found.Add(new("Git Bash", bash, ["--login", "-i"]));
        if (Existing(Path.Combine(system, "wsl.exe")) is { } wsl)
            foreach (var distro in WslDistributions(wsl)) found.Add(new(distro, wsl, ["-d", distro]));
        return found;
    }

    /// <summary><c>wsl.exe -l -q</c>: one distribution per line, UTF-16. Docker Desktop's own distributions are left out.</summary>
    static List<string> WslDistributions(string wsl)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(wsl, "-l -q")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.Unicode,
            });
            if (p is null) return [];
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(3000) || !output.Wait(1000))
            {
                try { p.Kill(); }
                catch (InvalidOperationException) { }
                return [];
            }
            return [.. output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => l.Trim('\0', '﻿'))
                .Where(l => l.Length > 0 && !l.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase))];
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return [];
        }
    }

    static List<ShellProfile> DetectUnix()
    {
        List<ShellProfile> found = [];
        // macOS terminals start login shells (the GUI's PATH is minimal); Linux ones don't.
        string[] args = OperatingSystem.IsMacOS() ? ["-l"] : [];
        void Add(string? path)
        {
            if (path is null || !File.Exists(path)) return;
            var name = Path.GetFileName(path);
            if (found.Any(f => f.Name == name)) return;
            found.Add(new(name, path, args));
        }
        Add(Environment.GetEnvironmentVariable("SHELL"));
        string[] shells = [];
        try { shells = File.Exists("/etc/shells") ? File.ReadAllLines("/etc/shells") : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        foreach (var name in new[] { "bash", "zsh", "fish" })
            Add(shells.Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith('/') && Path.GetFileName(l) == name && File.Exists(l)) ?? FindOnPath(name));
        Add("/bin/sh");
        return found;
    }

    static string? Existing(string path) => File.Exists(path) ? path : null;

    static string? FindOnPath(string file)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), file);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { } // a malformed PATH entry
        }
        return null;
    }
}
