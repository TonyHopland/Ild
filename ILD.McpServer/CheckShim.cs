using System.Net.Http.Headers;
using System.Text.Json;
using ModelContextProtocol;

namespace ILD.McpServer;

/// <summary>
/// <c>ild-mcp-server check-shim &lt;directory&gt; &lt;program&gt; [arguments…]</c>: what the wrapper named <c>&lt;program&gt;</c> in a run's
/// check shim directory starts (ADR-0045). When the command line is exactly an alias of one of the repository's checks, run in that
/// check's directory, it asks ILD for that check as <c>run_checks</c> does, prints the execution's log as it arrives and ends with the
/// check's exit code, so a result ILD already holds for the tree is printed at once and nothing runs. Any other command line, and every
/// one while <see cref="OffVariable"/> is <see cref="Off"/>, replaces this process with the real program: the repository's own copy
/// in the nearest <c>node_modules/.bin</c> from the current directory up to the worktree's root, else the first one of that name on
/// the <c>PATH</c>. Either way the <c>PATH</c> it gets is without the shim's own directory.
///
/// The shim never writes a result: they exist only because ILD ran the check. It calls ILD with the token of the launch, from
/// <c>config.json</c> in the directory, which the agent can read but not change.
/// </summary>
public sealed class CheckShim
{
    public const string Flag = "check-shim";

    /// <summary>The environment variable whose value <see cref="Off"/> makes the shim pass every command through. Drift warning: ILD.Core sets it by the same name and value (<c>CheckShimFiles.OffVariable</c>).</summary>
    public const string OffVariable = "ILD_CHECK_SHIM";

    public const string Off = "off";

    private const string ConfigName = "config.json";
    private const int PageLines = 1000;

    /// <summary>The program that replaces this process with a command: its arguments and the whole environment it gets; its exit code when it could not be started.</summary>
    public Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>, int> Exec { get; init; } =
        (program, arguments, environment) => McpServerLauncher.Exec(program, arguments, environment,
            // A program given as a path is the repository's copy, which run.tools cannot repair.
            program.Contains('/')
                ? $"[ild-check] {program} could not be started; reinstall the repository's dependencies"
                : $"[ild-check] {program} is not installed in this run; declare it in run.tools in ild.config.json (read from the base branch)");

    public IReadOnlyDictionary<string, string> Environment { get; init; } = McpServerLauncher.InheritedEnvironment();
    public string CurrentDirectory { get; init; } = Directory.GetCurrentDirectory();
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Error { get; init; } = Console.Error;

    /// <summary>How the API is reached; the default for a real run.</summary>
    public HttpMessageHandler? Handler { get; init; }

    /// <summary>How often a request is tried again while ILD does not answer it, and the wait before the first retry, which doubles.</summary>
    public int Retries { get; init; } = 6;

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The exit code of a command that lost contact with ILD while its check ran: neither a pass nor a failure of the suite.</summary>
    public const int LostContact = 75;

    /// <summary>How many seconds ILD may hold a request for the state of the check before answering that it is still running.</summary>
    public int PollSeconds { get; init; } = 2;

    /// <summary>Run <paramref name="args"/> (starting with <see cref="Flag"/>); returns the exit code, and only when the real program was not started in its place.</summary>
    public async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        if (args.Length < 3)
        {
            Error.WriteLine($"ild-check: usage: {Flag} <directory> <program> [arguments…]");
            return 2;
        }

        var directory = args[1];
        var program = args[2];
        IReadOnlyList<string> arguments = args[3..];

        var config = ReadConfig(directory);
        if (Environment.GetValueOrDefault(OffVariable) == Off)
            return PassThrough(config, directory, program, arguments);

        if (config is null)
        {
            Error.WriteLine($"[ild-check] cannot read {Path.Combine(directory, ConfigName)}; running {program} directly");
            return PassThrough(config, directory, program, arguments);
        }

        string[] commandLine = [program, .. arguments];
        var alias = config.Aliases.FirstOrDefault(a =>
            a.Argv.SequenceEqual(commandLine) && SameDirectory(a.Cwd, CurrentDirectory));
        return alias is null
            ? PassThrough(config, directory, program, arguments)
            : await RunCheckAsync(config, alias, directory, program, arguments, ct);
    }

    private async Task<int> RunCheckAsync(
        Config config, Alias alias, string directory, string program, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        using var http = new HttpClient(Handler ?? new HttpClientHandler(), disposeHandler: Handler is null)
        {
            BaseAddress = new Uri(config.ApiUrl.TrimEnd('/') + "/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiToken);
        var ild = new IldClient(http, new IldClientOptions(config.ApiUrl, config.ApiToken, config.RunId));

        string executionId;
        string treeHash;
        try
        {
            using var started = JsonDocument.Parse(await ild.PostJsonAsync(
                "api/v1/agent/checks/run", new { checks = new[] { alias.Check }, wait = false, fromCommand = true }, ct));
            var report = started.RootElement.GetProperty("checks")[0];
            executionId = report.GetProperty("executionId").GetString()!;
            treeHash = report.GetProperty("treeHash").GetString() ?? "";
            var cached = report.TryGetProperty("cached", out var c) && c.ValueKind == JsonValueKind.True;
            var state = report.GetProperty("state").GetString();
            Out.WriteLine($"[ild-check] {alias.Check} @ {Short(treeHash)}: {(cached ? $"cached ({state})" : state)}");
        }
        catch (Exception ex) when ((ex is McpException || IsMalformed(ex)) && !ct.IsCancellationRequested)
        {
            Error.WriteLine($"[ild-check] {alias.Check} was not started in ILD, so {program} runs directly: {ex.Message}");
            return PassThrough(config, directory, program, arguments);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 130;
        }

        try
        {
            return await FollowAsync(ild, alias.Check, executionId, treeHash, ct);
        }
        catch (McpException ex) when (!ct.IsCancellationRequested)
        {
            if (!IsTransient(ex))
            {
                Error.WriteLine($"[ild-check] {alias.Check}: {ex.Message}");
                return 1;
            }
            Error.WriteLine($"[ild-check] lost contact with ILD while {alias.Check} ran, so its result is unknown; it may still be running there: {ex.Message}");
            return LostContact;
        }
        catch (Exception ex) when (IsMalformed(ex) && !ct.IsCancellationRequested)
        {
            Error.WriteLine($"[ild-check] ILD answered about {alias.Check} with something that could not be read, so its result is unknown: {ex.Message}");
            return 1;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 130;
        }
    }

    /// <summary>
    /// Prints the log as it grows until the execution ends, then ends with what it reports. The execution followed is the one ILD
    /// reports for the id (one queued behind a copy of the suite ends up as the execution that holds the result), and a check that is
    /// run again at a changed tree starts its log over, so both start printing from the first line.
    /// </summary>
    private async Task<int> FollowAsync(IldClient ild, string check, string executionId, string treeHash, CancellationToken ct)
    {
        var next = 1;
        while (true)
        {
            // Read before the log, so a finished execution's log is read whole.
            using var waited = JsonDocument.Parse(await GetAsync(
                ild, $"api/v1/agent/checks/wait?ids={Uri.EscapeDataString(executionId)}&waitSeconds={PollSeconds}", ct));
            var finished = waited.RootElement.GetProperty("allDone").GetBoolean();
            var report = waited.RootElement.GetProperty("checks")[0];

            if (StringOf(report, "executionId") is { Length: > 0 } reported && reported != executionId)
            {
                executionId = reported;
                next = 1;
            }
            if (StringOf(report, "treeHash") is { Length: > 0 } tree && tree != treeHash)
            {
                treeHash = tree;
                next = 1;
                Out.WriteLine($"[ild-check] {check}: the tree changed, so the check runs again @ {Short(tree)}");
            }

            while (true)
            {
                using var page = JsonDocument.Parse(await GetAsync(
                    ild, $"api/v1/agent/checks/executions/{Uri.EscapeDataString(executionId)}/log?offset={next}&limit={PageLines}&raw=true", ct));
                var first = page.RootElement.GetProperty("firstLine").GetInt32();
                var last = page.RootElement.GetProperty("lastLine").GetInt32();
                var more = page.RootElement.GetProperty("hasMore").GetBoolean();
                if (last < first)
                    break;

                var lines = page.RootElement.GetProperty("text").GetString()!.Split('\n');
                // The last line of a log that is still being written may be half of one.
                var complete = finished || more ? lines.Length : lines.Length - 1;
                for (var i = 0; i < complete; i++)
                    Out.Write(lines[i] + "\n");
                Out.Flush();
                next = first + complete;
                if (!more)
                    break;
            }

            if (finished)
                return Conclude(check, report);
        }
    }

    // A request is tried again while ILD is not answering it, since a check that is still running must not end the command.
    private async Task<string> GetAsync(IldClient ild, string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await ild.GetRawAsync(path, ct);
            }
            catch (McpException ex) when (attempt < Retries && IsTransient(ex) && !ct.IsCancellationRequested)
            {
                await Task.Delay(RetryDelay * (1 << attempt), ct);
            }
        }
    }

    /// <summary>What reading an answer of ILD that is not the shape asked for fails with.</summary>
    private static bool IsMalformed(Exception ex) => ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException;

    private static bool IsTransient(McpException ex)
        => ex.Message.Contains("could not reach", StringComparison.Ordinal)
           || System.Text.RegularExpressions.Regex.IsMatch(ex.Message, @" failed: (5\d\d|408|429) ");

    private static string Short(string treeHash) => treeHash.Length > 12 ? treeHash[..12] : treeHash;

    private int Conclude(string check, JsonElement report)
    {
        var state = report.GetProperty("state").GetString();
        switch (state)
        {
            case "passed" or "failed":
                return report.TryGetProperty("exitCode", out var code) && code.ValueKind == JsonValueKind.Number
                    ? code.GetInt32()
                    : state == "passed" ? 0 : 1;
            case "error":
                Error.WriteLine($"[ild-check] {check} could not be run: {StringOf(report, "error") ?? "no reason given"}");
                return 1;
            default:
                Error.WriteLine($"[ild-check] {check} did not finish: {state}{(StringOf(report, "error") is { } why ? $": {why}" : "")}");
                return 1;
        }
    }

    private int PassThrough(Config? config, string directory, string program, IReadOnlyList<string> arguments)
    {
        var environment = Environment.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        environment[OffVariable] = Off;
        if (environment.TryGetValue("PATH", out var path))
            environment["PATH"] = string.Join(':', path.Split(':').Where(entry => !SameDirectory(entry, directory)));
        return Exec(RepositoryCopy(config?.Worktree, directory, program) ?? program, arguments, environment);
    }

    // As npx finds it, but never above the worktree: what lies there is not the repository's.
    private string? RepositoryCopy(string? worktree, string shimDirectory, string program)
    {
        if (string.IsNullOrEmpty(worktree))
            return null;

        var current = Path.GetFullPath(CurrentDirectory);
        var below = Path.GetRelativePath(worktree, current);
        if (below == ".." || below.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(below))
            return null;

        for (var folder = current; folder is not null; folder = SameDirectory(folder, worktree) ? null : Path.GetDirectoryName(folder))
        {
            var bin = Path.Combine(folder, "node_modules", ".bin");
            var copy = Path.Combine(bin, program);
            if (File.Exists(copy) && McpServerLauncher.LeadsSomewhere(copy) && !SameDirectory(bin, shimDirectory))
                return copy;
        }
        return null;
    }

    private static bool SameDirectory(string a, string b)
        => a.Length > 0 && b.Length > 0 && Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));

    private static string? StringOf(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed record Alias(string Check, string Cwd, IReadOnlyList<string> Argv);

    private sealed record Config(string ApiUrl, string ApiToken, string RunId, string? Worktree, IReadOnlyList<Alias> Aliases);

    private static Config? ReadConfig(string directory)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, ConfigName)));
            var root = document.RootElement;
            return new Config(
                root.GetProperty("apiUrl").GetString()!,
                root.GetProperty("apiToken").GetString()!,
                root.GetProperty("runId").GetString()!,
                StringOf(root, "worktree"),
                root.GetProperty("aliases").EnumerateArray()
                    .Select(a => new Alias(
                        a.GetProperty("check").GetString()!,
                        a.GetProperty("cwd").GetString()!,
                        a.GetProperty("argv").EnumerateArray().Select(w => w.GetString()!).ToList()))
                    .ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
