using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests;

/// <summary>
/// A provider whose login ILD would have to supply and does not hold ends the turn or step at once, naming the provider and the
/// way out, and no agent process is started. Providers that need no saved login still start.
/// </summary>
public class AdapterNotSignedInTests
{
    private const string Secret = "REAL-SECRET-0123456789";

    private sealed class FakeSource : IModelCredentialSource
    {
        public bool SignedIn { get; set; }
        public int Calls { get; private set; }

        public Task<ModelCredential?> ResolveAsync(AiProvider provider, string route, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(SignedIn
                ? new ModelCredential(new Uri("https://example.test"), Secret, ModelCredential.NoHeaders)
                : null);
        }

        public void Rejected(AiProvider provider, string route) { }
    }

    private static IServiceScopeFactory Scopes(FakeSource source)
        => new ServiceCollection().AddSingleton<IModelCredentialSource>(source).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    private static IAgentAdapter AdapterFor(string type, IServiceScopeFactory scopes) => type switch
    {
        "claude-code" => new ClaudeCodeAdapter(scopes),
        "codex" => new CodexAdapter(scopes),
        "copilot" => new CopilotAdapter(scopes),
        "opencode" => new OpenCodeAdapter(scopes),
        "pi" => new PiAdapter(scopes),
        "agy" => new AgyAdapter(scopes),
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    private static AgentExecutionContext Context(AiProvider provider, string worktree)
        => new(
            provider, "hi",
            new LoopRunContext(Guid.NewGuid(), Guid.NewGuid().ToString(), "Task", "Description", worktree, "main", new List<string>(), null),
            ExecutionCount: 1, Cancel: CancellationToken.None);

    private static AiProvider Provider(string type, string? key = null, string baseUrl = "")
        => new()
        {
            Id = Guid.NewGuid(), Name = "Sonnet", Type = type, ApiKey = key, BaseUrl = baseUrl, Model = type == "pi" ? "openai/gpt-5" : "m",
            Config = JsonSerializer.Serialize(new { binaryPath = "/nonexistent/cli" }),
        };

    [Theory]
    [InlineData("claude-code", "Sonnet isn't signed in. Use its Sign in button under Settings → AI Providers.")]
    [InlineData("codex", "Sonnet isn't signed in. Use its Sign in button under Settings → AI Providers.")]
    [InlineData("copilot", "Sonnet isn't signed in. Use its Sign in button under Settings → AI Providers.")]
    public async Task A_provider_without_a_login_ends_at_once_with_the_message_and_starts_nothing(string type, string message)
    {
        using var worktree = new TempDirectory();
        var source = new FakeSource();

        var result = await AdapterFor(type, Scopes(source)).ExecuteAsync(Context(Provider(type), worktree.Path));

        Assert.False(result.Success);
        Assert.Equal(message, result.Error);
        Assert.Equal(FailureKind.Interrupted, result.Failure);
        // A start would have failed on the missing binary instead, with the adapter's own error.
        Assert.DoesNotContain("-error]", result.Error);
        Assert.DoesNotContain(Secret, result.Error);
    }

    [Theory]
    [InlineData("opencode")]
    [InlineData("pi")]
    [InlineData("agy")]
    public async Task A_key_provider_without_a_login_says_to_add_the_key(string type)
    {
        using var worktree = new TempDirectory();
        var source = new FakeSource();
        // The saved key is what makes these providers Gateway; the fake source answering null is what makes them not signed in.
        var provider = Provider(type, key: "k", baseUrl: "http://localhost:1234/v1");

        var result = await AdapterFor(type, Scopes(source)).ExecuteAsync(Context(provider, worktree.Path));

        Assert.Equal("Sonnet isn't signed in. Add its API key under Settings → AI Providers.", result.Error);
        Assert.Equal(FailureKind.Interrupted, result.Failure);
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("codex")]
    [InlineData("copilot")]
    public async Task After_a_login_is_saved_the_next_call_starts(string type)
    {
        using var worktree = new TempDirectory();
        var source = new FakeSource();
        var adapter = AdapterFor(type, Scopes(source));
        var provider = Provider(type);

        var first = await adapter.ExecuteAsync(Context(provider, worktree.Path));
        source.SignedIn = true;
        var second = await adapter.ExecuteAsync(Context(provider, worktree.Path));

        Assert.True(ProviderSignIn.IsNotSignedIn(first.Error));
        Assert.False(ProviderSignIn.IsNotSignedIn(second.Error));
        Assert.Contains("-error]", second.Error);
    }

    [Theory]
    [InlineData("opencode", "", "http://localhost:1234/v1")]
    [InlineData("pi", "", "http://localhost:1234/v1")]
    [InlineData("pi", "", "")]
    [InlineData("agy", "", "")]
    public async Task A_provider_that_needs_no_saved_login_is_not_checked_and_starts(string type, string key, string baseUrl)
    {
        using var worktree = new TempDirectory();
        var source = new FakeSource();

        var result = await AdapterFor(type, Scopes(source)).ExecuteAsync(Context(Provider(type, key, baseUrl), worktree.Path));

        Assert.Equal(0, source.Calls);
        Assert.False(ProviderSignIn.IsNotSignedIn(result.Error));
        Assert.Contains("-error]", result.Error);
    }

    [Fact]
    public void The_gateway_message_is_read_as_an_interruption_so_a_login_lost_mid_run_parks_the_run()
    {
        var message = ProviderSignIn.NotSignedInMessage(Provider("claude-code"));

        Assert.Equal(FailureKind.Interrupted, AiFailureClassifier.Classify($"API Error: 403 {message}", "exit=1 stderr="));
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("ild-not-signed-in-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
