using System.Text;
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
/// A CLI that takes the prompt as one command-line argument (Copilot, Antigravity) cannot start with one over the operating system's limit, counted in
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

    private AgentExecutionContext Context(string type, string prompt, IReadOnlyList<PromptVariableSize>? variables = null, Guid? chat = null) => new(
        Provider: new AiProvider
        {
            Name = type + "-test",
            Type = type,
            BaseUrl = string.Empty,
            Model = "openai/gpt-5",
            Config = "{\"binaryPath\":\"/bin/agent\"}",
        },
        Prompt: prompt,
        RunContext: new LoopRunContext(Guid.NewGuid(), Guid.NewGuid().ToString(), "t", "d", _worktree, "main", [], null),
        ExecutionCount: 0,
        Cancel: TestContext.Current.CancellationToken,
        PromptVariables: variables)
    {
        ChatSessionId = chat,
    };

    [Fact]
    public async Task A_prompt_over_the_limit_fails_naming_its_size_the_limit_and_the_largest_variables_and_starts_no_process()
    {
        var result = await new CopilotAdapter(_scopes, environment: _environment).ExecuteAsync(Context(
            "copilot",
            new string('x', AgentPromptLimit.MaxArgumentBytes + 1),
            [new PromptVariableSize("small", 10), new PromptVariableSize("big", 130_000), new PromptVariableSize("medium", 5_000)]));

        Assert.False(result.Success);
        Assert.Equal(FailureKind.Failed, result.Failure);
        Assert.Contains("131,072 bytes", result.Error);
        Assert.Contains("131,071 bytes", result.Error);
        Assert.True(result.Error!.IndexOf("big (130,000 bytes)", StringComparison.Ordinal) < result.Error.IndexOf("medium (5,000 bytes)", StringComparison.Ordinal));
        Assert.Empty(_host.Started);
    }

    [Fact]
    public async Task A_prompt_of_exactly_the_limit_starts_the_agent()
    {
        await new CopilotAdapter(_scopes, environment: _environment).ExecuteAsync(
            Context("copilot", new string('x', AgentPromptLimit.MaxArgumentBytes)));

        Assert.Single(_host.Started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_launch_says_whether_its_owner_is_a_chat(bool chat)
    {
        var session = chat ? Guid.NewGuid() : (Guid?)null;

        await new ClaudeCodeAdapter(_scopes, environment: _environment).ExecuteAsync(Context("claude-code", "hello", chat: session));

        var started = Assert.Single(_host.Started);
        Assert.Equal(chat, started.OwnerIsChat);
    }

    [Fact]
    public async Task Multi_byte_text_is_counted_in_bytes_not_characters()
    {
        var prompt = new string('é', AgentPromptLimit.MaxArgumentBytes / 2 + 1);
        Assert.True(prompt.Length < AgentPromptLimit.MaxArgumentBytes);

        var result = await new CopilotAdapter(_scopes, environment: _environment).ExecuteAsync(Context("copilot", prompt));

        Assert.False(result.Success);
        Assert.Contains($"{prompt.Length * 2:N0} bytes", result.Error);
        Assert.Empty(_host.Started);
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("codex")]
    [InlineData("opencode")]
    [InlineData("pi")]
    public async Task A_prompt_far_over_the_limit_goes_over_standard_input_and_not_into_the_arguments(string type)
    {
        var prompt = new string('x', 500_000);
        IAgentAdapter adapter = type switch
        {
            "claude-code" => new ClaudeCodeAdapter(_scopes, environment: _environment),
            "codex" => new CodexAdapter(_scopes, environment: _environment),
            "opencode" => new OpenCodeAdapter(_scopes, environment: _environment),
            _ => new PiAdapter(_scopes, environment: _environment),
        };

        await adapter.ExecuteAsync(Context(type, prompt));

        var started = Assert.Single(_host.Started);
        Assert.All(started.Start.ArgumentList, a => Assert.True(a.Length < 100_000));
        Assert.True(started.Start.RedirectStandardInput);
        Assert.Equal(new UTF8Encoding(false), started.Start.StandardInputEncoding);
        Assert.Equal(prompt, _host.StartedProcesses[0].StdinText);
    }

    [Fact]
    public void Codex_reads_the_prompt_from_stdin_for_a_new_session_and_a_resumed_one()
    {
        var fresh = CodexAdapter.BuildRunProcessStartInfo("codex", "/tmp/wt");
        var resumed = CodexAdapter.BuildRunProcessStartInfo("codex", "/tmp/wt", "sess-1");

        Assert.Equal("-", fresh.ArgumentList[^1]);
        Assert.Equal(["resume", "sess-1", "-"], resumed.ArgumentList.TakeLast(3));
    }

    [Fact]
    public async Task A_child_whose_stdin_closes_early_does_not_fail_the_turn()
    {
        _host.StdinFactory = () => new ClosedExecStdin();
        _host.Script = _ => FakeCommandScript.Prints(
            "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\"}\n"
            + "{\"type\":\"assistant\",\"session_id\":\"s\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]}}\n"
            + "{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":false,\"result\":\"ok\"}\n");

        var result = await new ClaudeCodeAdapter(_scopes, environment: _environment).ExecuteAsync(
            Context("claude-code", new string('x', 500_000)));

        Assert.True(result.Success, result.Error);
    }

    [Fact]
    public async Task A_turn_that_times_out_while_its_prompt_is_unread_is_killed_and_reported_as_timed_out()
    {
        _host.StdinFactory = () => new UnreadStdin();
        _host.Script = _ => FakeCommandScript.Hangs();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var result = await new ClaudeCodeAdapter(_scopes, environment: _environment).ExecuteAsync(
            Context("claude-code", new string('x', 500_000)) with { Cancel = timeout.Token });

        Assert.False(result.Success);
        Assert.Contains("timed out", result.Error);
        Assert.True(Assert.Single(_host.StartedProcesses).WasKilled);
    }

    /// <summary>A stdin the child never reads: a write waits until it is cancelled, as one into a full pipe does.</summary>
    private sealed class UnreadStdin : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => await Task.Delay(Timeout.Infinite, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.Delay(Timeout.Infinite, cancellationToken);
    }

    /// <summary>An exec stdin whose socket the far end already closed: every write and flush fails as the exec stream does.</summary>
    private sealed class ClosedExecStdin : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new System.Net.WebSockets.WebSocketException("closed");
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new System.Net.WebSockets.WebSocketException("closed");
    }

    [Fact]
    public void Placeholders_name_the_loop_variables_a_template_uses_once_each()
    {
        Assert.Equal(
            ["plan", "notes"],
            PromptPlaceholderRegistry.LoopVariableNames("{{Var.plan}} {{ Var.notes }} {{Var.plan}} {{Global.x}} {{Node.Input}} {{Var.9bad}}"));
    }
}
