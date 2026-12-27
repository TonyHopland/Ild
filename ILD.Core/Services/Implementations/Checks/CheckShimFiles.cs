using System.Text;
using System.Text.Json;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.RunHosts.Local;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>
/// The files that put the <c>ild-check</c> shim ahead of the toolchains on a run's <c>PATH</c> (ADR-0045): one executable wrapper
/// per program the checks' aliases name, and the <c>config.json</c> they read, all in <c>AgentReadRoot/ild-check-shim/&lt;run id&gt;/</c>.
/// The config carries the launch's agent API token, so the files are owner-only like the MCP configs and go with the run
/// (<see cref="AgentRunFiles.DeleteAsync"/>) or, left by a killed process, with the startup sweep.
/// </summary>
internal static class CheckShimFiles
{
    private const string DirectorySegment = "ild-check-shim";
    private const string ConfigName = "config.json";

    /// <summary>Set to <see cref="Off"/> in the environment of a process that must not go through the shim: the real program the shim started, and with it everything that program starts, and ILD's own execution of a check.</summary>
    public const string OffVariable = "ILD_CHECK_SHIM";

    public const string Off = "off";

    /// <summary>The wrappers' directory, for the launch's <c>PATH</c>; <see cref="Files"/> are what a host that cannot share ILD's disk stages, <see cref="Executables"/> of them the wrappers.</summary>
    public sealed record Written(string Directory, IReadOnlyList<string> Files, IReadOnlyList<string> Executables, IReadOnlyList<string> Programs);

    /// <summary>
    /// Writes the wrappers and the config for <paramref name="checks"/>' aliases, each wrapper starting <paramref name="launcher"/>
    /// (the MCP server's apphost) in shim mode. Null when no alias names a program a wrapper can stand for, or a file cannot be
    /// written, which is logged: the agent then runs its commands unmediated.
    /// </summary>
    public static Written? TryWrite(
        Guid runId, string worktree, IReadOnlyDictionary<string, CheckConfig> checks, string apiUrl, string apiToken,
        string launcher, ILogger logger, IProcessEnvironment environment)
    {
        var aliases = checks
            .SelectMany(check => (check.Value.Aliases ?? []).Select(alias => (Check: check.Key, Config: check.Value, Argv: ExtraCliArgs.Tokenize(alias).Tokens)))
            .Where(a => a.Argv.Count > 0)
            .ToList();
        var refused = aliases.Select(a => a.Argv[0]).Where(program => !IsProgramName(program) || Unwrappable.Contains(program)).Distinct().ToList();
        if (refused.Count > 0)
            logger.LogWarning("The check aliases of run {RunId} name {Programs}, which get no ild-check wrapper: a shell or interpreter ahead of the agent on its PATH would switch the shim off for everything it runs, and other names cannot be a file name", runId, string.Join(", ", refused));
        aliases = aliases.Where(a => !refused.Contains(a.Argv[0])).ToList();
        if (aliases.Count == 0)
            return null;

        var root = IldMcpServer.AgentReadRoot(environment);
        var directory = Path.Combine(root, DirectorySegment, runId.ToString("N"));
        var config = new
        {
            apiUrl,
            apiToken,
            runId,
            worktree = Path.GetFullPath(worktree),
            aliases = aliases.Select(a => new
            {
                check = a.Check,
                cwd = Path.GetFullPath(Path.Combine(worktree, a.Config.Cwd ?? ".")),
                argv = a.Argv,
            }),
        };

        var written = new List<string>();
        var executables = new List<string>();
        try
        {
            AgentIsolation.CreateAgentReadDirectoryUnder(root, DirectorySegment, runId.ToString("N"));
            foreach (var program in aliases.Select(a => a.Argv[0]).Distinct(StringComparer.Ordinal))
            {
                var path = Path.Combine(directory, program);
                AgentIsolation.WriteAgentReadableFile(path, Encoding.UTF8.GetBytes(Wrapper(launcher, program)), executable: true);
                written.Add(path);
                executables.Add(path);
            }
            var configPath = Path.Combine(directory, ConfigName);
            AgentIsolation.WriteAgentReadableFile(configPath, JsonSerializer.SerializeToUtf8Bytes(config, JsonOptions));
            written.Add(configPath);
            return new Written(directory, written, executables, [.. executables.Select(Path.GetFileName)!]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not write the check shim in {Directory}, so the agent runs its commands without it: {Reason}", directory, ex.Message);
            return null;
        }
    }

    /// <summary>Removes the shim of a run. A file that cannot be removed throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>, as the other token files do.</summary>
    public static void Delete(Guid runId, IProcessEnvironment? environment = null)
    {
        var directory = Path.Combine(IldMcpServer.AgentReadRoot(environment ?? ProcessEnvironment.Current), DirectorySegment, runId.ToString("N"));
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    /// <summary>The shim directories written before <paramref name="writtenBeforeUtc"/>, this process's start: those of runs killed with an earlier process, for the startup sweep.</summary>
    internal static IEnumerable<string> StaleDirectories(string agentReadRoot, DateTime writtenBeforeUtc)
    {
        var shims = Path.Combine(agentReadRoot, DirectorySegment);
        return Directory.Exists(shims)
            ? Directory.EnumerateDirectories(shims).Where(directory => Directory.GetLastWriteTimeUtc(directory) < writtenBeforeUtc)
            : [];
    }

    // Starts the shim with this wrapper's own directory, where the config is, and the program it stands for.
    private static string Wrapper(string launcher, string program)
        => $"#!/bin/sh\nexec {Quote(launcher)} check-shim \"${{0%/*}}\" {Quote(program)} \"$@\"\n";

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    // A wrapper is a file named after the program, so the name must not reach outside the directory or need quoting to find.
    private static bool IsProgramName(string program)
        => program.Length > 0 && program[0] != '.' && program.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+');

    // Programs the agent CLI itself runs through: a wrapper for one would be started for the CLI, and switch the shim off for the whole session.
    private static readonly HashSet<string> Unwrappable = new(StringComparer.Ordinal)
    {
        "sh", "bash", "zsh", "dash", "ksh", "fish", "env", "node", "nodejs", "python", "python2", "python3", "perl", "ruby", "php", "deno", "bun",
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
