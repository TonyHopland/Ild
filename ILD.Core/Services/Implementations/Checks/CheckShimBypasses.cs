using System.Text.RegularExpressions;
using ILD.Core.Services.Implementations.Adapters;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>
/// Counts the shell commands an agent ran that are a check's command or alias but that the <c>ild-check</c> shim did not answer from the
/// check cache: the program is named by a path (<c>/usr/bin/dotnet</c>, <c>node_modules/.bin/vp</c>) or has no wrapper, or the command is a
/// check's own command that no alias covers. A bare program with a wrapper and the exact arguments of an alias goes through the shim and is
/// not counted. The commands are read from the tool markers, which keep the first 120 characters of a command on one line, so the count is
/// a lower bound.
/// </summary>
internal sealed partial class CheckShimBypasses
{
    private const int MaxShellDepth = 2;

    private static readonly string[] Wrappers = ["command", "exec", "time", "nohup", "env", "nice"];
    private static readonly string[] Shells = ["sh", "bash", "zsh", "dash"];
    private static readonly HashSet<string> ShellTools = new(StringComparer.Ordinal)
    {
        "bash", "sh", "shell", "commandexecution", "runshellcommand", "executebash", "execcommand", "localshell",
    };

    private readonly HashSet<string> _wrapped;
    private readonly List<string[]> _aliases;
    private readonly List<string[]> _matched;
    private int _count;

    /// <param name="wrappedPrograms">The programs the launch has a wrapper for; a command of any other program is never seen by the shim.</param>
    internal CheckShimBypasses(IEnumerable<CheckConfig> checks, IEnumerable<string> wrappedPrograms)
    {
        _wrapped = [.. wrappedPrograms];
        var all = checks.ToList();
        _aliases = all.SelectMany(c => c.Aliases ?? []).Select(a => ExtraCliArgs.Tokenize(a).Tokens.ToArray()).Where(a => a.Length > 0).ToList();
        _matched = _aliases.Concat(all.Select(c => ExtraCliArgs.Tokenize(c.Command).Tokens.ToArray())).Where(w => w.Length > 0).ToList();
    }

    /// <summary>The commands counted so far.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>Whether <paramref name="commandLine"/>, as an agent typed it into a shell, runs a check's command or alias past the shim.</summary>
    public bool IsBypass(string commandLine) => IsBypass(commandLine, depth: 0);

    /// <summary>
    /// <paramref name="next"/> as it is, after counting the commands in the shell tool markers (<c>[tool: Bash] dotnet test</c>)
    /// of each chunk it is given.
    /// </summary>
    public Func<string, Task> Observe(Func<string, Task>? next)
        => text =>
        {
            foreach (var line in text.Split('\n'))
                if (Marker().Match(line) is { Success: true } marker
                    && ShellTools.Contains(marker.Groups[1].Value.Replace("_", "").ToLowerInvariant())
                    && IsBypass(marker.Groups[2].Value))
                    Interlocked.Increment(ref _count);
            return next?.Invoke(text) ?? Task.CompletedTask;
        };

    private bool IsBypass(string commandLine, int depth)
    {
        foreach (var command in ExtraCliArgs.Commands(commandLine))
        {
            var words = Unwrap([.. command]);
            if (words.Count == 0) continue;

            if (Shells.Contains(Path.GetFileName(words[0])))
            {
                var flag = words.FindIndex(1, w => w.StartsWith('-') && !w.StartsWith("--") && w.Contains('c'));
                if (flag > 0 && flag + 1 < words.Count && depth < MaxShellDepth && IsBypass(words[flag + 1], depth + 1))
                    return true;
                continue;
            }

            var normalized = words.Skip(1).Prepend(Path.GetFileName(words[0])).ToArray();
            var answered = !words[0].Contains('/') && _wrapped.Contains(words[0]) && _aliases.Any(a => a.SequenceEqual(words));
            if (!answered && _matched.Any(m => m.SequenceEqual(normalized)))
                return true;
        }
        return false;
    }

    /// <summary>The command without the variable assignments and wrapper programs (<c>env</c>, <c>time</c>) in front of it, which pass it on to the <c>PATH</c> search as it is.</summary>
    private static List<string> Unwrap(List<string> command)
    {
        var index = 0;
        var wrapped = false;
        for (; index < command.Count; index++)
        {
            if (Wrappers.Contains(command[index]))
                wrapped = true;
            else if (!Assignment().IsMatch(command[index]) && !(wrapped && command[index].StartsWith('-')))
                break;
        }
        return command[index..];
    }

    [GeneratedRegex(@"^\[tool: ([^\]]+)\] (.+)$")]
    private static partial Regex Marker();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex Assignment();
}
