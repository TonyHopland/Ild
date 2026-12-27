using System.Collections;
using System.Runtime.InteropServices;

namespace ILD.McpServer;

/// <summary>What the check shim asks of libc and of its own process to become another program.</summary>
internal static class ProcessImage
{
    private const int CannotRun = 126;
    private const int NotFound = 127;

    private const int ENOENT = 2;
    private const int ENOTDIR = 20;
    private const int SIGPIPE = 13;

    /// <summary>
    /// Replace this process with <paramref name="command"/> (found on the <c>PATH</c> of <paramref name="environment"/> when it holds no slash)
    /// run with <paramref name="arguments"/> and exactly <paramref name="environment"/>. Returns only when it could not be started, as the exit code to fail with.
    /// <paramref name="notFoundLine"/> replaces the line written when the command is not found.
    /// </summary>
    internal static int Exec(
        string command, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string? notFoundLine = null)
    {
        var candidates = command.Contains('/')
            ? [command]
            : SearchPath(command, environment.GetValueOrDefault("PATH"));
        if (candidates.Count == 0)
            return CommandNotFound(command, notFoundLine);

        string?[] argv = [command, .. arguments, null];
        string?[] envp = [.. environment.Select(kv => $"{kv.Key}={kv.Value}"), null];

        // The runtime ignores SIGPIPE, and an ignored signal stays ignored across
        // execve, so the server would start with a disposition it never chose.
        signal(SIGPIPE, IntPtr.Zero);

        var errno = ENOENT;
        foreach (var candidate in candidates)
        {
            execve(candidate, argv, envp);
            var error = Marshal.GetLastPInvokeError();
            // Like execvp: a candidate that is not there lets the search go on,
            // while one that is there but cannot be run is the answer.
            if (errno is ENOENT or ENOTDIR)
                errno = error;
        }

        return errno is ENOENT or ENOTDIR
            ? CommandNotFound(command, notFoundLine)
            : Fail(CannotRun, $"cannot run {command}: {Marshal.GetPInvokeErrorMessage(errno)}");
    }

    // Read once into a copy: .NET keeps its own view of the environment, and only
    // an explicit envp hands the server what this process holds plus the file's.
    internal static Dictionary<string, string> InheritedEnvironment()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            environment[(string)variable.Key] = (string?)variable.Value ?? "";
        return environment;
    }

    private static List<string> SearchPath(string command, string? path)
        => (path ?? "")
            .Split(':')
            .Select(directory => Path.Combine(directory.Length == 0 ? "." : directory, command))
            .Where(File.Exists)
            .ToList();

    private static int CommandNotFound(string command, string? line)
    {
        if (line is null)
            return Fail(NotFound, $"{command}: command not found");
        Console.Error.WriteLine(line);
        return NotFound;
    }

    private static int Fail(int exitCode, string message)
    {
        Console.Error.WriteLine($"ild-check-shim: {message}");
        return exitCode;
    }

    /// <summary>Whether what <paramref name="path"/> names is there once its links are followed; <see cref="File.Exists"/> also answers yes for a link to nothing.</summary>
    internal static bool LeadsSomewhere(string path) => access(path, F_OK) == 0;

    private const int F_OK = 0;

    [DllImport("libc")]
    private static extern int access(string path, int mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int execve(string path, string?[] argv, string?[] envp);

    [DllImport("libc")]
    private static extern IntPtr signal(int signum, IntPtr handler);
}
