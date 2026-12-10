using System.Text.RegularExpressions;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>
/// Counts the shell commands an agent ran that are a check's command or alias but that the <c>ild-check</c> shim never saw:
/// the program is named by a path (<c>/usr/bin/dotnet</c>, <c>node_modules/.bin/vp</c>), or the command is a check's own command
/// that no alias covers. A bare program with the exact arguments of an alias goes through the shim and is not counted.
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

    private readonly List<string[]> _aliases;
    private readonly List<string[]> _matched;
    private int _count;

    internal CheckShimBypasses(IEnumerable<CheckConfig> checks)
    {
        var all = checks.ToList();
        _aliases = all.SelectMany(c => c.Aliases ?? []).Select(a => ShellWords.Split(a).ToArray()).Where(a => a.Length > 0).ToList();
        _matched = _aliases.Concat(all.Select(c => ShellWords.Split(c.Command).ToArray())).Where(w => w.Length > 0).ToList();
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
        foreach (var command in ShellWords.Commands(commandLine))
        {
            var words = Unwrap(command);
            if (words.Count == 0) continue;

            if (Shells.Contains(Path.GetFileName(words[0])))
            {
                var flag = words.FindIndex(1, w => w.StartsWith('-') && !w.StartsWith("--") && w.Contains('c'));
                if (flag > 0 && flag + 1 < words.Count && depth < MaxShellDepth && IsBypass(words[flag + 1], depth + 1))
                    return true;
                continue;
            }

            var normalized = words.Skip(1).Prepend(Path.GetFileName(words[0])).ToArray();
            var named = words[0].Contains('/');
            if (_matched.Any(m => m.SequenceEqual(normalized)) && (named || !_aliases.Any(a => a.SequenceEqual(words))))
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
