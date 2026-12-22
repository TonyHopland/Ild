using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests;

/// <summary>What a launch holds while it runs, against a move or a delete of its agent.</summary>
public sealed class AiAgentLaunchTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly AiUsageLeases _leases = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AiProvider> SeedAsync(string name, bool isDefault = false)
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = name, Type = "claude-code", Parallelism = 1, CreatedAt = DateTime.UtcNow };
        await _db.Providers.CreateWithAgentAsync(provider, isDefault: isDefault);
        return provider;
    }

    private Task MoveAsync(Guid agentId, Guid providerId)
        => _db.Fresh().AiAgents.Where(a => a.Id == agentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.AiProviderId, providerId), Ct);

    private sealed class MovingAdapter(Func<Task> whileRunning) : IAgentAdapter
    {
        public string Name => "Moving";
        public string[] SupportedProviderTypes => ["claude-code"];
        public ConfigFieldDescriptor[] ConfigSchema => [];
        public AdapterModelSupport ModelSupport => AdapterModelSupport.Unsupported;
        public AgentAdapterTraits Traits => AgentAdapterTraits.None;

        public async Task<NodeExecutionResult> ExecuteAsync(AgentExecutionContext context)
        {
            await whileRunning();
            return NodeExecutionResult.Ok("done");
        }
    }

    [Fact]
    public async Task An_agent_moved_during_a_node_releases_the_slot_it_claimed_on_the_old_provider()
    {
        var old = await SeedAsync("old", isDefault: true);
        var target = await SeedAsync("target");
        var tracker = new AiProviderConcurrencyTracker();
        var adapter = new MovingAdapter(async () =>
        {
            // The slot and the leases are held while the node runs, on the provider it started on.
            Assert.False(tracker.HasCapacity(new AiSlot(old.Id, 1, old.Id, 1)));
            await MoveAsync(old.Id, target.Id);
            Assert.True(_leases.IsProviderInUse(old.Id));
            Assert.Null(_leases.TryReserveProvider(old.Id));
            Assert.Null(_leases.TryReserveAgent(old.Id));
        });
        var services = new ServiceCollection()
            .AddSingleton(NoPackageFeeds.Resolver)
            .AddSingleton(_db.Providers)
            .AddSingleton<ILoopRunStore>(_db.LoopRuns)
            .AddSingleton(Mock.Of<IWorkItemManager>(m => m.GetWorkItemAsync(It.IsAny<string>())
                == Task.FromResult<WorkItemView?>(new WorkItemView { Id = "WI-1" })))
            .AddSingleton<IAgentAdapterRegistry>(new SingleAdapterRegistry(adapter))
            .AddSingleton<IAiProviderConcurrencyTracker>(tracker)
            .AddSingleton<IAiUsageLeases>(_leases)
            .BuildServiceProvider();
        var node = new LoopNode { Id = Guid.NewGuid(), NodeType = NodeType.AI, Config = "{\"prompt\":\"work\"}" };
        var run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = "WI-1", Status = LoopRunStatus.Running };

        var outcomes = new List<NodeOutcome>();
        await foreach (var outcome in new AINodeExecutor().ExecuteAsync(new NodeExecutionContext(run, node, services, Ct)))
            outcomes.Add(outcome);

        Assert.IsType<NodeOutcome.Success>(outcomes[^1]);
        Assert.True(tracker.HasCapacity(new AiSlot(old.Id, 1, old.Id, 1)));
        Assert.True(tracker.HasCapacity(new AiSlot(target.Id, 1, old.Id, 1)));
        Assert.False(_leases.IsProviderInUse(old.Id));
        Assert.False(_leases.IsAgentInUse(old.Id));
    }

    [Fact]
    public async Task A_launch_follows_a_move_made_since_its_agent_was_picked()
    {
        var old = await SeedAsync("old");
        var target = await SeedAsync("target");
        var picked = (await _db.Providers.GetAiAgentByIdAsync(old.Id))!;
        await MoveAsync(old.Id, target.Id);

        using var launch = await AiAgentLaunch.BeginAsync(_db.Providers, _leases, picked, Ct);

        Assert.Equal(target.Id, launch!.Agent.AiProviderId);
        Assert.True(_leases.IsProviderInUse(target.Id));
        Assert.False(_leases.IsProviderInUse(old.Id));
    }

    [Fact]
    public async Task A_launch_waits_out_a_delete_and_finds_its_agent_gone()
    {
        var provider = await SeedAsync("only");
        var picked = (await _db.Providers.GetAiAgentByIdAsync(provider.Id))!;
        var reserved = _leases.TryReserveAgent(provider.Id)!;

        var launching = AiAgentLaunch.BeginAsync(_db.Providers, _leases, picked, Ct);
        Assert.False(launching.IsCompleted);
        await _db.Fresh().AiAgents.Where(a => a.Id == provider.Id).ExecuteDeleteAsync(Ct);
        reserved.Dispose();

        Assert.Null(await launching);
        Assert.False(_leases.IsProviderInUse(provider.Id));
    }

    [Fact]
    public async Task A_launch_whose_second_read_fails_holds_nothing()
    {
        var provider = await SeedAsync("only");
        var picked = (await _db.Providers.GetAiAgentByIdAsync(provider.Id))!;
        var store = new Mock<IProviderStore>();
        store.SetupSequence(s => s.ReadAiAgentAsync(picked.Id))
            .ReturnsAsync(picked)
            .ThrowsAsync(new InvalidOperationException("read failed"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => AiAgentLaunch.BeginAsync(store.Object, _leases, picked, Ct));

        Assert.False(_leases.IsAgentInUse(provider.Id));
        Assert.False(_leases.IsProviderInUse(provider.Id));
    }

    [Fact]
    public async Task A_save_that_read_its_agent_before_a_move_does_not_undo_it()
    {
        var old = await SeedAsync("old");
        var target = await SeedAsync("target");
        var stale = (await _db.Providers.GetAiAgentByIdAsync(old.Id))!;
        await MoveAsync(old.Id, target.Id);
        stale.Name = "renamed";

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => _db.Providers.UpdateAiAgentAsync(stale));

        Assert.Equal(target.Id, (await _db.Fresh().AiAgents.AsNoTracking().SingleAsync(a => a.Id == old.Id, Ct)).AiProviderId);
    }
}
