using System.Collections;
using System.Text;

namespace PostFree.Core.Terminal;

/// <summary>Starts a shell on a local pseudo-terminal: ConPTY on Windows, a POSIX pty (posix_openpt + posix_spawn) on macOS and Linux.</summary>
public static class LocalPty
{
    /// <summary>
    /// Starts <paramref name="profile"/> in <paramref name="directory"/> (the user's home when null or missing) with the given grid
    /// size. Throws <see cref="IOException"/> when the shell can't be started.
    /// </summary>
    public static ITerminalConnection Start(ShellProfile profile, string? directory, TerminalSize size)
    {
        var dir = directory is { Length: > 0 } && Directory.Exists(directory) ? directory : System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        var env = ShellEnvironment();
        return OperatingSystem.IsWindows()
            ? ConPtyConnection.Start(profile, dir, size, env)
            : UnixPtyConnection.Start(profile, dir, size, env);
    }

    /// <summary>This process's environment plus what a colour terminal sets.</summary>
    static SortedDictionary<string, string> ShellEnvironment()
    {
        var env = new SortedDictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry e in System.Environment.GetEnvironmentVariables())
            if (e.Key is string k && e.Value is string v) env[k] = v;
        env["TERM"] = "xterm-256color";
        env["COLORTERM"] = "truecolor";
        env["TERM_PROGRAM"] = "PostFree";
        if (OperatingSystem.IsMacOS() && !env.ContainsKey("LANG")) env["LANG"] = "en_US.UTF-8"; // apps started from Finder get no locale
        return env;
    }

    /// <summary>A Windows command line from an executable and arguments (CommandLineToArgvW quoting rules).</summary>
    internal static string CommandLine(string command, IEnumerable<string> args)
    {
        var sb = new StringBuilder();
        Append(command);
        foreach (var a in args)
        {
            sb.Append(' ');
            Append(a);
        }
        return sb.ToString();

        void Append(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0)
            {
                sb.Append(arg);
                return;
            }
            sb.Append('"');
            var slashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\') slashes++;
                else if (c == '"')
                {
                    sb.Append('\\', slashes * 2 + 1).Append('"');
                    slashes = 0;
                }
                else
                {
                    sb.Append('\\', slashes).Append(c);
                    slashes = 0;
                }
            }
            sb.Append('\\', slashes * 2).Append('"');
        }
    }
}
