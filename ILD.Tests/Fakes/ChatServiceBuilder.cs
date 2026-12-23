using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Moq;

namespace ILD.Tests.Fakes;

/// <summary>
/// A <see cref="ChatService"/> over a <see cref="TestDb"/> with a working default for every dependency,
/// so a test names only what it is about. A property left null gets the default.
/// </summary>
internal sealed class ChatServiceBuilder(TestDb db)
{
    public AppDbContext? Context { get; set; }
    public IProviderStore? Providers { get; set; }
    public IAgentAdapterRegistry? Registry { get; set; }
    public IChatNotifier? Notifier { get; set; }
    public ChatOptions? Options { get; set; }
    public ILoopRunStore? LoopRuns { get; set; }
    public IChatLoopScratchpad? LoopScratchpad { get; set; }
    public ChatCloneCoordinator? ChatClones { get; set; }
    public IRunChatFolders? RunHost { get; set; }
    public IWorkItemManager? WorkItems { get; set; }
    public IChatTitleScheduler? Titles { get; set; }
    public IChatScheduleNotifier? Schedules { get; set; }
    public IAgentTokenService? AgentTokens { get; set; }
    public ChatPreparations? Preparations { get; set; }
    public IChatFollowService? Follows { get; set; }
    public IAiUsageLeases? Leases { get; set; }
    public ClaudeProjectFolders? ClaudeProjects { get; set; }
    public IEgressPolicy? EgressPolicy { get; set; }

    public ChatService Build()
    {
        var context = Context ?? db.Context;
        var notifier = Notifier ?? Mock.Of<IChatNotifier>();
        return new ChatService(
            context,
            Providers ?? db.Providers,
            Registry ?? Mock.Of<IAgentAdapterRegistry>().WithDeclaredTraits(),
            notifier,
            Options ?? new ChatOptions { ScratchRoot = Path.Combine(Path.GetTempPath(), "ild-chat-tests") },
            LoopRuns ?? db.LoopRuns,
            LoopScratchpad ?? new ChatLoopScratchpad(),
            ChatClones ?? new ChatCloneCoordinator(),
            RunHost ?? LocalRunHost.Shared,
            WorkItems ?? Mock.Of<IWorkItemManager>(),
            Titles ?? Mock.Of<IChatTitleScheduler>(),
            Schedules ?? Mock.Of<IChatScheduleNotifier>(),
            ClaudeProjects ?? TestClaudeProjectFolders.Instance,
            EgressPolicy ?? EgressPolicies.Reporting(NetworkMode.Monitor),
            AgentTokens ?? new AgentTokenService(context),
            Preparations ?? new ChatPreparations(notifier),
            Follows ?? NoFollows(),
            Leases ?? new AiUsageLeases());
    }

    private static IChatFollowService NoFollows()
    {
        var follows = new Mock<IChatFollowService>();
        follows.Setup(f => f.ListAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ChatItemView>());
        return follows.Object;
    }
}
