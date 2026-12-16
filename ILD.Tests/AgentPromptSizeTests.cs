using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests;

/// <summary>
/// A CLI that takes the prompt as one command-line argument cannot start with one over the operating system's limit, counted in
/// bytes: the step fails with the sizes before any process exists.
/// </summary>
public class AgentPromptSizeTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "ild-prompt-size-" + Guid.NewGuid().ToString("N"));
    private readonly TestProcessEnvironment _environment;
    private readonly FakeRunHost _host;
    private readonly IServiceScopeFactory _scopes;
    private readonly string _worktree;

    public AgentPromptSizeTests()
    {
        _worktree = Path.Combine(_tempDir, "work");
        Directory.CreateDirectory(_tempDir);
        var dll = Path.Combine(_tempDir, "ild-mcp-server.dll");
        File.WriteAllText(dll, "");
        _environment = new TestProcessEnvironment
        {
            { "ILD_MCP_SERVER_DLL", dll },
            { "ILD_API_URL", "http://api.invalid:1234" },
            { "ILD_API_TOKEN", "test-token" },
            { "ILD_AGENT_READ_ROOT", Path.Combine(_tempDir, "read") },
        };
        _host = new FakeRunHost().WithDirectory(_worktree);
        var services = new ServiceCollection();
        services.AddSingleton<IRunHost>(_host);
        _scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private AgentExecutionContext Context(string type, string prompt, IReadOnlyList<PromptVariableSize>? variables = null) => new(
        Provider: new AiProvider
        {
            Name = type + "-test",
            Type = type,
            BaseUrl = string.Empty,
            Model = string.Empty,
            Config = "{\"binaryPath\":\"/bin/agent\"}",
        },
        Prompt: prompt,
        RunContext: new LoopRunContext(Guid.NewGuid(), Guid.NewGuid().ToString(), "t", "d", _worktree, "main", [], null),
        ExecutionCount: 0,
        Cancel: TestContext.Current.CancellationToken,
        PromptVariables: variables);

    [Fact]
    public async Task A_prompt_over_the_limit_fails_naming_its_size_the_limit_and_the_largest_variables_and_starts_no_process()
    {
        var result = await new ClaudeCodeAdapter(_scopes, environment: _environment).ExecuteAsync(Context(
            "claude-code",
            new string('x', AgentPromptLimit.MaxArgumentBytes + 1),
            [new PromptVariableSize("small", 10), new PromptVariableSize("big", 130_000), new PromptVariableSize("medium", 5_000)]));

        Assert.False(result.Success);
        Assert.True(result.NoRetry);
        Assert.Equal(FailureKind.Failed, result.Failure);
        Assert.Contains("131,072 bytes", result.Error);
        Assert.Contains("131,071 bytes", result.Error);
        Assert.True(result.Error!.IndexOf("big (130,000 bytes)", StringComparison.Ordinal) < result.Error.IndexOf("medium (5,000 bytes)", StringComparison.Ordinal));
        Assert.Empty(_host.Started);
    }

    [Fact]
    public async Task A_prompt_of_exactly_the_limit_starts_the_agent()
    {
        await new ClaudeCodeAdapter(_scopes, environment: _environment).ExecuteAsync(
            Context("claude-code", new string('x', AgentPromptLimit.MaxArgumentBytes)));

        Assert.Single(_host.Started);
    }

    [Fact]
    public async Task Multi_byte_text_is_counted_in_bytes_not_characters()
    {
        var prompt = new string('é', AgentPromptLimit.MaxArgumentBytes / 2 + 1);
        Assert.True(prompt.Length < AgentPromptLimit.MaxArgumentBytes);

        var result = await new CodexAdapter(_scopes, environment: _environment).ExecuteAsync(Context("codex", prompt));

        Assert.False(result.Success);
        Assert.Contains($"{prompt.Length * 2:N0} bytes", result.Error);
        Assert.Empty(_host.Started);
    }

    [Fact]
    public async Task Pi_takes_its_prompt_over_standard_input_so_size_does_not_stop_it()
    {
        await new PiAdapter(_scopes, environment: _environment).ExecuteAsync(
            Context("pi", new string('x', AgentPromptLimit.MaxArgumentBytes * 2)));

        Assert.Single(_host.Started);
    }

    [Fact]
    public void Placeholders_name_the_loop_variables_a_template_uses_once_each()
    {
        Assert.Equal(
            ["plan", "notes"],
            PromptPlaceholderRegistry.LoopVariableNames("{{Var.plan}} {{ Var.notes }} {{Var.plan}} {{Global.x}} {{Node.Input}} {{Var.9bad}}"));
    }
}
