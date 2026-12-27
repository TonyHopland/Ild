using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests;

/// <summary>
/// Every execution through an adapter the registry hands out holds the managed
/// agent's in-use lease for exactly its duration, so the auto-updater never
/// swaps the CLI under a run.
/// </summary>
public class AgentAdapterRegistryLeaseTests
{
    private sealed class Probe
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Throw;
    }

    private sealed class BlockingAdapter(Probe probe) : IAgentAdapter
    {
        public string Name => "Blocking";
        public string[] SupportedProviderTypes => ["opencode", "custom"];
        public ConfigFieldDescriptor[] ConfigSchema => [];
        public AdapterModelSupport ModelSupport => AdapterModelSupport.Unsupported;
        public AgentAdapterTraits Traits => AgentAdapterTraits.None;

        public async Task<NodeExecutionResult> ExecuteAsync(AgentExecutionContext ctx)
        {
            probe.Entered.TrySetResult();
            await probe.Release.Task;
            if (probe.Throw) throw new InvalidOperationException("adapter blew up");
            return NodeExecutionResult.Ok("done");
        }
    }

    private static (IAgentAdapterRegistry Registry, IManagedAgentUsage Usage, Probe Probe) Build(IRunCommands? runs = null)
    {
        var probe = new Probe();
        var usage = new ManagedAgentUsage();
        var services = new ServiceCollection();
        if (runs is not null) services.AddSingleton(runs);
        var sp = services
            .AddSingleton(probe)
            .AddSingleton<IManagedAgentUsage>(usage)
            .AddSingleton<IAgentAdapter, BlockingAdapter>()
            .AddSingleton<IAgentAdapterRegistry, AgentAdapterRegistry>()
            .BuildServiceProvider();
        return (sp.GetRequiredService<IAgentAdapterRegistry>(), usage, probe);
    }

    private static AgentExecutionContext ContextFor(AiProvider provider)
        => new(
            provider,
            "prompt",
            new LoopRunContext(Guid.NewGuid(), Guid.NewGuid().ToString(), "t", "d", "/tmp/none", "main", new List<string>(), null),
            1,
            CancellationToken.None);

    private static AiProvider Provider(string type) => new() { Name = "p", Type = type, BaseUrl = "", Model = "" };

    [Fact]
    public async Task The_lease_is_held_while_the_adapter_runs_and_released_on_success()
    {
        var (registry, usage, probe) = Build();
        var provider = Provider("opencode");

        var run = registry.ResolveForProvider(provider)().ExecuteAsync(ContextFor(provider));
        await probe.Entered.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.True(usage.IsBusy("opencode"));
        Assert.False(usage.IsBusy("pi"));

        probe.Release.SetResult();
        await run.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        Assert.False(usage.IsBusy("opencode"));
    }

    [Fact]
    public async Task The_lease_is_released_when_the_adapter_throws()
    {
        var (registry, usage, probe) = Build();
        probe.Throw = true;
        var provider = Provider("OpenCode");

        var run = registry.ResolveForProvider(provider)().ExecuteAsync(ContextFor(provider));
        await probe.Entered.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        Assert.True(usage.IsBusy("opencode"));

        probe.Release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.False(usage.IsBusy("opencode"));
    }

    [Fact]
    public async Task A_step_whose_agent_cannot_be_had_says_that_it_waited_and_why_it_fails_without_launching_it()
    {
        var runs = new Mock<IRunCommands>();
        runs.Setup(r => r.PrepareAgentAsync("/tmp/none", ManagedAgentCatalog.OpenCode, It.IsAny<Func<Task>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, ManagedAgent _, Func<Task>? onWaiting, CancellationToken _) =>
            {
                await onWaiting!();
                throw new AgentUnavailableException("OpenCode is not installed.");
            });
        var (registry, _, probe) = Build(runs.Object);
        var provider = Provider("opencode");
        var progress = new List<string>();

        var result = await registry.ResolveForProvider(provider)().ExecuteAsync(
            ContextFor(provider) with { ProgressCallback = text => { progress.Add(text); return Task.CompletedTask; } });

        Assert.Equal((false, "OpenCode is not installed."), (result.Success, result.Error));
        Assert.Equal(["Waiting for OpenCode to be installed…\n"], progress);
        Assert.False(probe.Entered.Task.IsCompleted);
    }

    [Theory]
    [InlineData("/usr/local/bin/opencode", true)]
    [InlineData("/usr/local/bin/opencode-nightly", false)]
    public async Task Only_a_provider_whose_binary_is_not_the_agents_launches_without_preparing_it(string binaryPath, bool prepared)
    {
        var runs = new Mock<IRunCommands>();
        var (registry, _, probe) = Build(runs.Object);
        var provider = Provider("opencode");
        provider.Config = $$"""{"binaryPath":"{{binaryPath}}"}""";
        probe.Release.SetResult();

        await registry.ResolveForProvider(provider)().ExecuteAsync(ContextFor(provider));

        runs.Verify(r => r.PrepareAgentAsync("/tmp/none", ManagedAgentCatalog.OpenCode, null, It.IsAny<CancellationToken>()), prepared ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task A_provider_type_that_is_not_a_managed_agent_holds_no_lease()
    {
        var (registry, usage, probe) = Build();
        var provider = Provider("custom");

        var run = registry.ResolveForProvider(provider)().ExecuteAsync(ContextFor(provider));
        await probe.Entered.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        foreach (var agent in ManagedAgentCatalog.All)
            Assert.False(usage.IsBusy(agent.Key));

        probe.Release.SetResult();
        await run.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
    }
}
