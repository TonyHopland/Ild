using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Tests;

/// <summary>What a run's agent launch is given for the <c>ild-check</c> shim (ADR-0045): the wrappers, the config, the <c>PATH</c>, and the count of commands that got past it.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class CheckShimLaunchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ild-check-launch-").FullName;
    private readonly string _worktree;
    private readonly string _launcher;
    private readonly TestProcessEnvironment _environment;
    private readonly Guid _run = Guid.NewGuid();

    public CheckShimLaunchTests()
    {
        _worktree = Directory.CreateDirectory(Path.Combine(_root, "worktree")).FullName;
        var server = Directory.CreateDirectory(Path.Combine(_root, "server")).FullName;
        File.WriteAllText(Path.Combine(server, "ild-mcp-server.dll"), "");
        _launcher = Path.Combine(server, "ild-mcp-server");
        File.WriteAllText(_launcher, "#!/bin/sh\necho \"launcher $*\"\n");
        File.SetUnixFileMode(_launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _environment = new TestProcessEnvironment
        {
            { "ILD_AGENT_READ_ROOT", Path.Combine(_root, "agent-read") },
            { "ILD_MCP_SERVER_DLL", Path.Combine(server, "ild-mcp-server.dll") },
            { "ILD_API_URL", "http://ild.example:5000" },
            { "ILD_API_TOKEN", "launch-token" },
        };
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CheckConfig Check(string command, string? cwd = null, params string[] aliases)
        => new() { Command = command, Cwd = cwd, Aliases = [.. aliases] };

    private IReadOnlyDictionary<string, CheckConfig> Checks() => new Dictionary<string, CheckConfig>
    {
        ["backend"] = Check("dotnet test --logger \"trx\"", null, "dotnet test"),
        ["frontend"] = Check("vp test --run", "frontend", "vp test --run", "vp test"),
    };

    private CheckShimFiles.Written Write()
        => CheckShimFiles.TryWrite(_run, _worktree, Checks(), "http://ild.example:5000", "launch-token", _launcher, NullLogger.Instance, _environment)!;

    [Fact]
    public async Task One_executable_wrapper_stands_for_each_program_the_aliases_name_and_starts_the_shim_in_its_directory()
    {
        var written = Write();

        Assert.Equal(["dotnet", "vp"], written.Executables.Select(Path.GetFileName).Order());
        Assert.Equal(written.Directory, Path.GetDirectoryName(written.Executables[0]));
        Assert.Equal(written.Executables.Append(Path.Combine(written.Directory, "config.json")), written.Files);
        Assert.All(written.Executables, wrapper => Assert.True(File.GetUnixFileMode(wrapper).HasFlag(UnixFileMode.UserExecute)));
        Assert.False(File.GetUnixFileMode(Path.Combine(written.Directory, "config.json")).HasFlag(UnixFileMode.UserExecute));

        var started = await RunAsync(Path.Combine(written.Directory, "vp"), "test", "a b");

        Assert.Equal($"launcher check-shim {written.Directory} vp test a b", started.Trim());
    }

    [Fact]
    public void The_config_holds_the_launchs_token_and_each_alias_as_words_with_the_checks_absolute_directory()
    {
        var written = Write();

        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(written.Directory, "config.json")));
        var root = config.RootElement;
        Assert.Equal("launch-token", root.GetProperty("apiToken").GetString());
        Assert.Equal("http://ild.example:5000", root.GetProperty("apiUrl").GetString());
        Assert.Equal(_run, root.GetProperty("runId").GetGuid());
        Assert.Equal(_worktree, root.GetProperty("worktree").GetString());
        Assert.Equal(
            [
                ("backend", _worktree, "dotnet test"),
                ("frontend", Path.Combine(_worktree, "frontend"), "vp test --run"),
                ("frontend", Path.Combine(_worktree, "frontend"), "vp test"),
            ],
            root.GetProperty("aliases").EnumerateArray()
                .Select(a => (a.GetProperty("check").GetString(), a.GetProperty("cwd").GetString(), string.Join(' ', a.GetProperty("argv").EnumerateArray().Select(w => w.GetString()))))
                .ToList());
    }

    [Fact]
    public void An_alias_that_is_not_a_plain_program_name_gets_no_wrapper()
    {
        var checks = new Dictionary<string, CheckConfig>
        {
            ["a"] = Check("x", null, "./run-tests", "../evil test", "'quoted name' x", ".hidden t"),
        };

        Assert.Null(CheckShimFiles.TryWrite(_run, _worktree, checks, "http://ild.example", "t", _launcher, NullLogger.Instance, _environment));
    }

    [Fact]
    public void A_shell_or_interpreter_named_by_an_alias_gets_no_wrapper_because_it_would_switch_the_shim_off_for_the_whole_session()
    {
        var checks = new Dictionary<string, CheckConfig>
        {
            ["a"] = Check("x", null, "node test.js", "bash test.sh", "python -m pytest", "dotnet test"),
        };

        var written = CheckShimFiles.TryWrite(_run, _worktree, checks, "http://ild.example", "t", _launcher, NullLogger.Instance, _environment)!;

        Assert.Equal(["dotnet"], written.Programs);
        Assert.Equal(["dotnet"], written.Executables.Select(Path.GetFileName));
    }

    [Fact]
    public void A_run_with_no_aliases_gets_no_files()
    {
        var checks = new Dictionary<string, CheckConfig> { ["a"] = Check("dotnet test") };

        Assert.Null(CheckShimFiles.TryWrite(_run, _worktree, checks, "http://ild.example", "t", _launcher, NullLogger.Instance, _environment));
        Assert.False(Directory.Exists(Path.Combine(_root, "agent-read")));
    }

    [Fact]
    public void The_shim_goes_with_its_run_and_the_startup_sweep_clears_what_an_earlier_process_left()
    {
        var written = Write();
        var other = CheckShimFiles.TryWrite(Guid.NewGuid(), _worktree, Checks(), "http://ild.example", "t", _launcher, NullLogger.Instance, _environment)!;
        var started = DateTime.UtcNow;
        Directory.SetLastWriteTimeUtc(written.Directory, started.AddMinutes(-5));
        Directory.SetLastWriteTimeUtc(other.Directory, started.AddMinutes(5));

        Assert.Equal([written.Directory], CheckShimFiles.StaleDirectories(Path.Combine(_root, "agent-read"), started));
        Assert.Empty(CheckShimFiles.StaleDirectories(Path.Combine(_root, "missing"), started));

        CheckShimFiles.Delete(_run, _environment);
        CheckShimFiles.Delete(Guid.NewGuid(), _environment);

        Assert.False(Directory.Exists(written.Directory));
        Assert.True(Directory.Exists(other.Directory));
    }

    [Fact]
    public async Task A_launch_gets_the_wrappers_first_on_its_PATH_declared_as_agent_files_and_its_shell_commands_counted()
    {
        File.WriteAllText(Path.Combine(_worktree, "ild.config.json"), JsonSerializer.Serialize(new
        {
            checks = new Dictionary<string, object>
            {
                ["backend"] = new { command = "dotnet test --logger trx", aliases = new[] { "dotnet test" } },
            },
        }));
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var ctx = Context(progress: _ => Task.CompletedTask, environment: new Dictionary<string, string> { ["PATH"] = "/opt/feeds", ["FEED"] = "x" }, files: ["/feeds/npmrc"]);

        var shim = await AgentCheckShim.PrepareAsync(scopes, ctx, _environment, NullLogger.Instance);
        var launched = shim!.Apply(ctx);

        var directory = Path.Combine(_root, "agent-read", "ild-check-shim", _run.ToString("N"));
        Assert.Equal($"{directory}:/opt/feeds", launched.Environment!["PATH"]);
        Assert.Equal("x", launched.Environment["FEED"]);
        Assert.Equal(["/feeds/npmrc", Path.Combine(directory, "dotnet"), Path.Combine(directory, "config.json")], launched.AgentFiles);
        Assert.Equal([Path.Combine(directory, "dotnet")], launched.AgentExecutables);

        await launched.ProgressCallback!("\n[tool: Bash] /usr/bin/dotnet test\n");
        await launched.ProgressCallback!("\n[tool: Bash] dotnet test\n");
        await launched.ProgressCallback!("\n[tool: Read] /usr/bin/dotnet test\n");

        var counted = shim.Count(NodeExecutionResult.Ok("done"));
        Assert.Equal(1, counted.Usage!.CheckShimBypasses);
        var withTokens = shim.Count(NodeExecutionResult.Ok("done") with { Usage = new TokenUsage(5, 6, null) }).Usage!;
        Assert.Equal((5, 6, 1), (withTokens.InputTokens, withTokens.OutputTokens, withTokens.CheckShimBypasses));
        Assert.Null(shim.Count(NodeExecutionResult.Fail("no")).Usage);
    }

    [Fact]
    public async Task No_shim_is_made_for_a_chat_or_a_repository_without_checks_and_without_a_native_server_no_wrapper_is_written()
    {
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var chat = Context() with { ChatSessionId = Guid.NewGuid() };
        Assert.Null(await AgentCheckShim.PrepareAsync(scopes, chat, _environment, NullLogger.Instance));
        Assert.Null(await AgentCheckShim.PrepareAsync(scopes, Context(), _environment, NullLogger.Instance));

        File.WriteAllText(Path.Combine(_worktree, "ild.config.json"), """{"checks":{"a":{"command":"dotnet test","aliases":["dotnet test"]}}}""");
        File.Delete(_launcher);
        var measured = await AgentCheckShim.PrepareAsync(scopes, Context(), _environment, NullLogger.Instance);

        Assert.NotNull(measured);
        Assert.Null(measured.Apply(Context()).Environment);
        Assert.False(Directory.Exists(Path.Combine(_root, "agent-read")));
    }

    [Fact]
    public async Task A_launch_without_a_token_gets_no_wrapper()
    {
        File.WriteAllText(Path.Combine(_worktree, "ild.config.json"), """{"checks":{"a":{"command":"dotnet test","aliases":["dotnet test"]}}}""");
        _environment.Set("ILD_API_TOKEN", null);
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var shim = await AgentCheckShim.PrepareAsync(scopes, Context(), _environment, NullLogger.Instance);

        Assert.Null(shim!.Apply(Context()).AgentFiles);
        Assert.False(Directory.Exists(Path.Combine(_root, "agent-read")));
    }

    [Fact]
    public void The_local_host_puts_the_wrappers_directory_ahead_of_the_rest_of_the_PATH()
    {
        var psi = ILD.Core.Services.RunHosts.Local.LocalRunHost.Launch(
            ILD.Core.Services.RunHosts.RunCommand.Agent(
                new ProcessStartInfo("claude") { WorkingDirectory = _worktree }, _run, null, ILD.Data.Enums.NetworkMode.Off,
                new Dictionary<string, string?> { ["PATH"] = "/shim/dir" }),
            EgressProxyTests.Creds);

        Assert.StartsWith("/shim/dir:", psi.Environment["PATH"]);
        Assert.Contains("/usr/bin", psi.Environment["PATH"]);
    }

    [Theory]
    [InlineData("/usr/bin/dotnet test", true)]
    [InlineData("./node_modules/.bin/vp test --run", true)]
    [InlineData("cd frontend && /usr/local/bin/vp test --run", true)]
    [InlineData("FOO=1 /usr/bin/dotnet test", true)]
    [InlineData("env DOTNET_CLI=1 /usr/bin/dotnet test", true)]
    [InlineData("bash -lc '/usr/bin/dotnet test'", true)]
    [InlineData("/bin/bash -lc \"cd x && node_modules/.bin/vp test --run\"", true)]
    [InlineData("dotnet test --logger \"trx\"", true)]
    [InlineData("dotnet test --logger trx | tail -5", true)]
    [InlineData("dotnet test", false)]
    [InlineData("vp test --run", false)]
    [InlineData("cd frontend && vp test --run", false)]
    [InlineData("env FOO=1 dotnet test", false)]
    [InlineData("command dotnet test", false)]
    [InlineData("time dotnet test", false)]
    [InlineData("bash -lc 'dotnet test'", false)]
    [InlineData("dotnet test --filter Foo", false)]
    [InlineData("/usr/bin/dotnet build", false)]
    [InlineData("vp test", false)]
    [InlineData("/usr/bin/vp test", false)]
    [InlineData("echo dotnet test", false)]
    [InlineData("", false)]
    public void A_command_is_a_bypass_when_it_is_a_checks_command_or_alias_that_the_shim_did_not_see(string command, bool bypass)
    {
        var bypasses = new CheckShimBypasses([
            Check("dotnet test --logger \"trx\"", null, "dotnet test"),
            Check("vp test --run", "frontend", "vp test --run"),
        ], ["dotnet", "vp"]);

        Assert.Equal(bypass, bypasses.IsBypass(command));
    }

    [Fact]
    public async Task Only_the_shell_tool_markers_of_a_chunk_are_counted_and_the_chunk_is_passed_on_unchanged()
    {
        var seen = new List<string>();
        var bypasses = new CheckShimBypasses([Check("dotnet test", null, "dotnet test")], ["dotnet"]);
        var observe = bypasses.Observe(text => { seen.Add(text); return Task.CompletedTask; });

        await observe("narration /usr/bin/dotnet test\n[tool: Bash] /usr/bin/dotnet test\n[tool: Bash] dotnet test\n[tool: Write] /usr/bin/dotnet test\n");
        await observe("[tool: command_execution] /bin/bash -lc '/usr/bin/dotnet test'\n[tool: bash] ./dotnet test");

        Assert.Equal(3, bypasses.Count);
        Assert.Equal(2, seen.Count);
        await new CheckShimBypasses([], []).Observe(null)("anything");
    }

    [Fact]
    public void A_command_whose_program_has_no_wrapper_is_a_bypass_though_it_matches_an_alias_exactly()
    {
        var checks = new[] { Check("dotnet test", null, "dotnet test") };

        Assert.False(new CheckShimBypasses(checks, ["dotnet"]).IsBypass("dotnet test"));
        Assert.True(new CheckShimBypasses(checks, []).IsBypass("dotnet test"));
    }

    private AgentExecutionContext Context(
        Func<string, Task>? progress = null, Dictionary<string, string>? environment = null, IReadOnlyList<string>? files = null)
        => new(
            new ILD.Data.Entities.AiProvider { Name = "p", Type = "claude-code", BaseUrl = "", Model = "" },
            "prompt",
            new LoopRunContext(_run, "WI-1", "t", "d", _worktree, "main", [], ""),
            1,
            Ct,
            ProgressCallback: progress,
            Environment: environment,
            AgentFiles: files);

    private static async Task<string> RunAsync(string program, params string[] arguments)
    {
        var psi = new ProcessStartInfo(program) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi)!;
        var output = await process.StandardOutput.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        Assert.Equal(0, process.ExitCode);
        return output;
    }
}
