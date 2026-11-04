using System.Text;
using PostFree.Core.Ssh;

namespace PostFree.Core.ServerOps;

/// <summary>
/// Runs commands on one host, for the server tabs and the log view: to the end, streamed line by line, and a directory listing.
/// <paramref name="input"/> is written to the command's standard input and then closed (how a sudo password travels: never in the
/// command line). <see cref="SshRemoteExec"/> is the real one; tests hand in a scripted one.
/// </summary>
public interface IRemoteExec
{
    Task<SshExecResult> RunAsync(string command, string? input, CancellationToken ct);

    /// <summary>Hands each line of output and of error output to <paramref name="line"/> as it arrives (pool threads); returns the exit code.</summary>
    Task<int?> StreamAsync(string command, string? input, Action<string> line, CancellationToken ct);

    /// <summary>The entries of <paramref name="directory"/> (SFTP), folders with a trailing '/', sorted by name.</summary>
    Task<IReadOnlyList<string>> ListAsync(string directory, CancellationToken ct);
}

/// <summary>
/// <see cref="IRemoteExec"/> over the workspace's pooled SSH connection of a host. <paramref name="target"/> is read at the start of each
/// call, on the caller's thread (the UI thread: it resolves the active environment and local state).
/// </summary>
public sealed class SshRemoteExec(SshConnections connections, Func<SshTarget> target) : IRemoteExec
{
    public Task<SshExecResult> RunAsync(string command, string? input, CancellationToken ct)
    {
        var t = target();
        return Task.Run(async () =>
        {
            using var lease = await connections.ConnectAsync(t, ct).ConfigureAwait(false);
            using var cmd = lease.Client.CreateCommand(command);
            var run = cmd.ExecuteAsync(ct);
            await WriteInputAsync(cmd, input, ct).ConfigureAwait(false);
            await run.ConfigureAwait(false);
            return new SshExecResult(cmd.ExitStatus, cmd.Result, cmd.Error);
        }, ct);
    }

    public Task<int?> StreamAsync(string command, string? input, Action<string> line, CancellationToken ct)
    {
        var t = target();
        return Task.Run(async () =>
        {
            using var lease = await connections.ConnectAsync(t, ct).ConfigureAwait(false);
            using var cmd = lease.Client.CreateCommand(command);
            var run = cmd.ExecuteAsync(ct);
            await WriteInputAsync(cmd, input, ct).ConfigureAwait(false);
            await Task.WhenAll(Pump(cmd.OutputStream, line, ct), Pump(cmd.ExtendedOutputStream, line, ct), run).ConfigureAwait(false);
            return cmd.ExitStatus;
        }, ct);
    }

    public Task<IReadOnlyList<string>> ListAsync(string directory, CancellationToken ct)
    {
        var t = target();
        return Task.Run<IReadOnlyList<string>>(async () =>
        {
            using var sftp = await connections.OpenSftpAsync(t, ct).ConfigureAwait(false);
            List<string> names = [];
            await foreach (var f in sftp.Client.ListDirectoryAsync(directory, ct).ConfigureAwait(false))
                if (f.Name is not ("." or "..")) names.Add(f.IsDirectory ? f.Name + "/" : f.Name);
            names.Sort(StringComparer.Ordinal);
            return names;
        }, ct);
    }

    static async Task WriteInputAsync(Renci.SshNet.SshCommand cmd, string? input, CancellationToken ct)
    {
        if (input is null) return;
        var stdin = cmd.CreateInputStream();
        await using (stdin.ConfigureAwait(false))
            await stdin.WriteAsync(Encoding.UTF8.GetBytes(input), ct).ConfigureAwait(false);
    }

    static async Task Pump(Stream stream, Action<string> line, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } text) line(text);
    }
}

/// <summary>
/// Privileged commands: <c>sudo</c> unless the login is root. With the host's stored password, <c>sudo -S -p ''</c> reads it from
/// standard input (never in the command line, so it isn't in the remote process list or shell history); without one,
/// <c>sudo -n</c> works only where sudo needs no password, and says so otherwise.
/// </summary>
public static class Sudo
{
    /// <summary>The command line and the standard input that runs <paramref name="command"/> (a shell command line) as root.</summary>
    public static (string Command, string? Input) Build(string command, string? password, bool isRoot)
    {
        if (isRoot) return (command, null);
        return string.IsNullOrEmpty(password)
            ? ($"sudo -n -- sh -c {Quote(command)}", null)
            : ($"sudo -S -p '' -- sh -c {Quote(command)}", password + "\n");
    }

    /// <summary>A sudo refusal turned into a sentence; null when the error isn't one.</summary>
    public static string? Explain(string error) =>
        error.Contains("a password is required", StringComparison.OrdinalIgnoreCase) || error.Contains("a terminal is required", StringComparison.OrdinalIgnoreCase)
            ? "This needs sudo, which asks for a password: store the host's password (Edit host), or allow passwordless sudo for this user."
        : error.Contains("incorrect password", StringComparison.OrdinalIgnoreCase) || error.Contains("Sorry, try again", StringComparison.OrdinalIgnoreCase)
            ? "sudo refused the host's stored password."
        : error.Contains("not in the sudoers", StringComparison.OrdinalIgnoreCase) || error.Contains("is not allowed to", StringComparison.OrdinalIgnoreCase)
            ? "This user may not use sudo here."
        : null;

    /// <summary>A POSIX shell single-quoted word: <c>it's</c> → <c>'it'\''s'</c>.</summary>
    public static string Quote(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
