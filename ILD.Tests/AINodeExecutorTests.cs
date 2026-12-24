using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests;

public class AINodeExecutorTests
{
    private static NodeExecutionContext BuildCtx(
        LoopNode node,
        LoopRun run,
        IServiceProvider sp)
        => new(run, node, sp, CancellationToken.None);

    private static LoopRun MakeRun() => new()
    {
        Id = Guid.NewGuid(),
        WorkItemId = "WI-1",
    };

    private static LoopNode MakeNode(string? configJson) => new()
    {
        Id = Guid.NewGuid(),
        NodeType = NodeType.AI,
        Config = configJson,
    };

    private static IServiceProvider BuildServices(
        IProviderStore providerStore,
        ILoopRunStore? loopRunStore = null,
        IWorkItemManager? workItemManager = null,
        IAgentAdapterRegistry? registry = null,
        WorkItemView? workItem = null,
        IAiProviderConcurrencyTracker? concurrency = null,
        IEgressPolicy? egressPolicy = null,
        IAgentTokenService? agentTokens = null,
        IPromptRenderingService? rendering = null)
    {
        var wi = workItem ?? new WorkItemView { Id = "WI-1", RepositoryId = null };
        var wimMock = workItemManager ?? Mock.Of<IWorkItemManager>(m =>
            m.GetWorkItemAsync(It.IsAny<string>()) == Task.FromResult<WorkItemView?>(wi));

        var lrsMock = loopRunStore ?? Mock.Of<ILoopRunStore>(m =>
            m.GetByIdAsync(It.IsAny<Guid>()) == Task.FromResult<LoopRun?>(null) &&
            m.GetRunNodesAsync(It.IsAny<Guid>()) == Task.FromResult<IReadOnlyList<LoopRunNode>>(Array.Empty<LoopRunNode>()));

        var services = new ServiceCollection();

        services.AddSingleton(NoPackageFeeds.Resolver);
        services.AddAgentLaunch(providerStore);
        services.AddSingleton(lrsMock);
        services.AddSingleton(wimMock);
        // When no registry is supplied the executor fails with "No agent adapter
        // registry", which proves provider resolution succeeded. Match-rule
        // routing tests pass a fake registry so a real output is produced.
        if (registry is not null)
            services.AddSingleton(registry);
        if (concurrency is not null)
            services.AddSingleton(concurrency);
        if (rendering is not null)
            services.AddSingleton(rendering);
        if (egressPolicy is not null)
            services.AddSingleton(egressPolicy);
        if (agentTokens is not null)
            services.AddSingleton(agentTokens);
        return services.BuildServiceProvider();
    }

    /// <summary>Adapter that returns a fixed result, ignoring the request.</summary>
    private sealed class StubAdapter(NodeExecutionResult result) : IAgentAdapter
    {
        public string Name => "stub";
        public string[] SupportedProviderTypes => ["stub"];
        public ConfigFieldDescriptor[] ConfigSchema => [];
        public AdapterModelSupport ModelSupport => AdapterModelSupport.Unsupported;
        public AgentAdapterTraits Traits => AgentAdapterTraits.None;
        public Task<NodeExecutionResult> ExecuteAsync(AgentExecutionContext context) => Task.FromResult(result);
    }

    private static IAgentAdapterRegistry RegistryReturning(NodeExecutionResult result)
    {
        var adapter = new StubAdapter(result);
        return Mock.Of<IAgentAdapterRegistry>(r =>
            r.ResolveForProvider(It.IsAny<AiProvider>()) == (Func<IAgentAdapter>)(() => adapter)
            && r.GetTraits(It.IsAny<string?>()) == AgentAdapterTraits.None);
    }

    private static (IServiceProvider sp, Mock<IProviderStore> store) BuildServicesWithDefaultProvider(
        NodeExecutionResult adapterResult)
    {
        var provider = new AiProvider
        {
            Id = Guid.NewGuid(),
            Name = "default",
            Type = "stub",
            Parallelism = 1,
            CreatedAt = DateTime.UtcNow,
        };
        var providerStore = new Mock<IProviderStore>();
        providerStore.SetupDefaultAgent(provider.Agent(isDefault: true));
        var sp = BuildServices(providerStore.Object, registry: RegistryReturning(adapterResult));
        return (sp, providerStore);
    }

    private static async Task<NodeOutcome> LastOutcomeAsync(string configJson, NodeExecutionResult adapterResult)
    {
        var (sp, _) = BuildServicesWithDefaultProvider(adapterResult);
        var executor = new AINodeExecutor();
        var ctx = BuildCtx(MakeNode(configJson), MakeRun(), sp);

        NodeOutcome? last = null;
        await foreach (var o in executor.ExecuteAsync(ctx))
            last = o;
        return last!;
    }

    private sealed class CapturingAdapter : IAgentAdapter
    {
        public AgentExecutionContext? Seen { get; private set; }
        public string Name => "capture";
        public string[] SupportedProviderTypes => ["stub"];
        public ConfigFieldDescriptor[] ConfigSchema => [];
        public AdapterModelSupport ModelSupport => AdapterModelSupport.Unsupported;
        public AgentAdapterTraits Traits => AgentAdapterTraits.None;

        public Task<NodeExecutionResult> ExecuteAsync(AgentExecutionContext context)
        {
            Seen = context;
            return Task.FromResult(NodeExecutionResult.Ok("done"));
        }
    }

    private static async Task<NetworkMode> LaunchModeOfAsync(IEgressPolicy? policy)
    {
        var adapter = new CapturingAdapter();
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "default", Type = "stub", Parallelism = 1, CreatedAt = DateTime.UtcNow };
        var providerStore = new Mock<IProviderStore>();
        providerStore.SetupDefaultAgent(provider.Agent(isDefault: true));
        var registry = Mock.Of<IAgentAdapterRegistry>(r =>
            r.ResolveForProvider(It.IsAny<AiProvider>()) == (Func<IAgentAdapter>)(() => adapter)
            && r.GetTraits(It.IsAny<string?>()) == AgentAdapterTraits.None);
        var sp = BuildServices(providerStore.Object, registry: registry, egressPolicy: policy);

        await foreach (var _ in new AINodeExecutor().ExecuteAsync(BuildCtx(MakeNode("{}"), MakeRun(), sp))) { }

        return adapter.Seen!.NetworkMode;
    }

    [Theory]
    [InlineData(NetworkMode.Off)]
    [InlineData(NetworkMode.Blacklist)]
    public async Task An_AI_node_launches_in_the_mode_the_policy_reports(NetworkMode mode)
        => Assert.Equal(mode, await LaunchModeOfAsync(EgressPolicies.Reporting(mode)));

    [Fact]
    public async Task An_AI_node_without_a_policy_launches_proxied_as_Monitor()
        => Assert.Equal(NetworkMode.Monitor, await LaunchModeOfAsync(null));

    private sealed class RecordingTokens : IAgentTokenService
    {
        public List<(AgentTokenSource Source, Guid Id)> Issued { get; } = [];
        public List<Guid> Revoked { get; } = [];

        public Task<IssuedAgentToken> IssueAsync(AgentTokenSource source, Guid sourceId, DateTime? expiresAt = null, CancellationToken ct = default)
        {
            Issued.Add((source, sourceId));
            return Task.FromResult(new IssuedAgentToken(Guid.NewGuid(), $"token-{Issued.Count}"));
        }

        public Task RevokeAsync(Guid tokenId, CancellationToken ct = default)
        {
            Revoked.Add(tokenId);
            return Task.CompletedTask;
        }

        public Task<AgentTokenIdentity?> AuthenticateAsync(string token, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RevokeAllForAsync(AgentTokenSource source, Guid sourceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RevokeAllLiveAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class ThrowingAdapter : IAgentAdapter
    {
        public string Name => "throwing";
        public string[] SupportedProviderTypes => ["stub"];
        public ConfigFieldDescriptor[] ConfigSchema => [];
        public AdapterModelSupport ModelSupport => AdapterModelSupport.Unsupported;
        public AgentAdapterTraits Traits => AgentAdapterTraits.None;
        public Task<NodeExecutionResult> ExecuteAsync(AgentExecutionContext context) => throw new InvalidOperationException("boom");
    }

    private static (IServiceProvider Sp, RecordingTokens Tokens) BuildTokenServices(IAgentAdapter adapter)
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "default", Type = "stub", Parallelism = 1, CreatedAt = DateTime.UtcNow };
        var providerStore = new Mock<IProviderStore>();
        providerStore.SetupDefaultAgent(provider.Agent(isDefault: true));
        var registry = Mock.Of<IAgentAdapterRegistry>(r =>
            r.ResolveForProvider(It.IsAny<AiProvider>()) == (Func<IAgentAdapter>)(() => adapter)
            && r.GetTraits(It.IsAny<string?>()) == AgentAdapterTraits.None);
        var tokens = new RecordingTokens();
        return (BuildServices(providerStore.Object, registry: registry, agentTokens: tokens), tokens);
    }

    [Fact]
    public async Task An_AI_node_launches_with_a_token_for_its_run_and_revokes_it_when_the_launch_ends()
    {
        var adapter = new CapturingAdapter();
        var (sp, tokens) = BuildTokenServices(adapter);
        var run = MakeRun();

        await foreach (var _ in new AINodeExecutor().ExecuteAsync(BuildCtx(MakeNode("{}"), run, sp))) { }

        Assert.Equal("token-1", adapter.Seen!.AgentApiToken);
        Assert.Equal([(AgentTokenSource.Run, run.Id)], tokens.Issued);
        Assert.Single(tokens.Revoked);
    }

    [Fact]
    public async Task An_AI_node_whose_adapter_throws_still_revokes_its_token()
    {
        var (sp, tokens) = BuildTokenServices(new ThrowingAdapter());

        await foreach (var _ in new AINodeExecutor().ExecuteAsync(BuildCtx(MakeNode("{}"), MakeRun(), sp))) { }

        Assert.Single(tokens.Issued);
        Assert.Single(tokens.Revoked);
    }

    // Two rules both match "REJECT and review" (the first case-insensitively);
    // last-match-wins must route to whichever pattern sits later in the output.
    private const string TwoRuleConfig =
        @"{""matchRules"":[{""pattern"":""reject"",""edgeName"":""Reject""},{""pattern"":""review"",""edgeName"":""Review""}]}";

    [Fact]
    public async Task Matching_output_routes_to_last_matching_rules_custom_edge_case_insensitively()
    {
        var outcome = await LastOutcomeAsync(TwoRuleConfig, NodeExecutionResult.Ok("REJECT and review"));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal(EdgeType.Custom, success.Edge);
        // "review" sits later in the output, so it wins despite being the later rule.
        Assert.Equal("Review", success.EdgeName);
    }

    [Fact]
    public async Task Rule_order_does_not_decide_the_winner_only_position_in_the_output()
    {
        // Same two rules, reversed configuration order — the output is unchanged,
        // so the winner must be unchanged too.
        const string reversed =
            @"{""matchRules"":[{""pattern"":""review"",""edgeName"":""Review""},{""pattern"":""reject"",""edgeName"":""Reject""}]}";

        var outcome = await LastOutcomeAsync(reversed, NodeExecutionResult.Ok("REJECT and review"));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal("Review", success.EdgeName);
    }

    // Matching sets no RegexOptions beyond IgnoreCase, so ^ and $ bind to the
    // whole output rather than to a line. The anchoring cases pin the advice in
    // the Chat Context loop authoring guide (ChatService.LoopAuthoringGuide) to
    // what SelectLastMatchingRule actually does: the guide recommends (?m)
    // precisely because the bare anchors misroute in silence, and calls
    // unanchored tokens the riskier form.
    [Theory]
    // Bare anchors bind to the whole output, so the verdict never fires and the node falls through to OnSuccess.
    [InlineData(
        @"{""matchRules"":[{""pattern"":""^TO_REVIEW$"",""edgeName"":""Review""}]}",
        "Tests pass and the diff is small.\nTO_REVIEW",
        EdgeType.OnSuccess, null)]
    // Unanchored, an incidental mention is the last and only match, so it routes.
    [InlineData(
        @"{""matchRules"":[{""pattern"":""TO_REVIEW"",""edgeName"":""Review""}]}",
        "This is not a TO_REVIEW situation; parking for a human.",
        EdgeType.Custom, "Review")]
    // A backreference is applied left-to-right; RegexOptions.RightToLeft would silently lose the rule.
    [InlineData(
        @"{""matchRules"":[{""pattern"":""(approve)\\s+\\1"",""edgeName"":""Approve""}]}",
        "approve approve",
        EdgeType.Custom, "Approve")]
    // Alternation takes the first viable branch, so the 7-char match feeds the tie-break and the longer literal rule wins.
    [InlineData(
        @"{""matchRules"":[{""pattern"":""approve|approve with nits"",""edgeName"":""Short""},{""pattern"":""approve with nits"",""edgeName"":""Long""}]}",
        "verdict: approve with nits",
        EdgeType.Custom, "Long")]
    public async Task Regex_routing_follows_how_the_pattern_reads(string config, string output, EdgeType edge, string? edgeName)
    {
        var outcome = await LastOutcomeAsync(config, NodeExecutionResult.Ok(output));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal(edge, success.Edge);
        Assert.Equal(edgeName, success.EdgeName);
    }

    [Fact]
    public async Task An_inline_multiline_anchored_verdict_routes_on_the_closing_line()
    {
        const string config =
            @"{""matchRules"":[{""pattern"":""(?m)^TO_REVIEW$"",""edgeName"":""Review""}]}";

        var outcome = await LastOutcomeAsync(
            config, NodeExecutionResult.Ok("Tests pass and the diff is small.\nTO_REVIEW"));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal(EdgeType.Custom, success.Edge);
        Assert.Equal("Review", success.EdgeName);
    }

    // The regression this rule change exists for: a reviewer that narrates its
    // reasoning mentions "reject" on the way to approving, and used to be routed
    // down the reject edge.
    [Fact]
    public async Task Narrated_verdict_routes_on_the_closing_word_not_an_earlier_mention()
    {
        const string config =
            @"{""matchRules"":[{""pattern"":""reject"",""edgeName"":""Reject""},{""pattern"":""approve"",""edgeName"":""Approve""}]}";

        var outcome = await LastOutcomeAsync(
            config,
            NodeExecutionResult.Ok("I found no reason to reject, so: approve"));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal(EdgeType.Custom, success.Edge);
        Assert.Equal("Approve", success.EdgeName);
    }

    [Theory]
    [InlineData("The timer only finished.")]
    [InlineData("Only the wait timer finished. My review stands: seven blocking findings. CHANGES_REQUESTED")]
    public async Task A_wake_up_turn_after_a_verdict_keeps_the_verdict_edge_and_the_full_findings(string wakeUp)
    {
        const string Findings = "Review of the branch:\n1. First finding\n2. Second finding\n3. Third finding\n\nCHANGES_REQUESTED";

        var outcome = await LastOutcomeAsync(
            @"{""matchRules"":[{""pattern"":""APPROVED"",""edgeName"":""Approved""},{""pattern"":""CHANGES_REQUESTED"",""edgeName"":""ChangesRequested""}]}",
            NodeExecutionResult.Ok(Findings + "\n\n" + wakeUp));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal(EdgeType.Custom, success.Edge);
        Assert.Equal("ChangesRequested", success.EdgeName);
        Assert.Contains("2. Second finding", success.Output);
    }

    [Fact]
    public async Task A_rule_matching_repeatedly_is_judged_by_its_last_occurrence()
    {
        // "reject" appears first, but its LAST occurrence is after "approve" —
        // only that last occurrence may be compared, so Reject wins.
        var outcome = await LastOutcomeAsync(
            @"{""matchRules"":[{""pattern"":""reject"",""edgeName"":""Reject""},{""pattern"":""approve"",""edgeName"":""Approve""}]}",
            NodeExecutionResult.Ok("reject? cannot approve this — reject"));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal("Reject", success.EdgeName);
    }

    [Fact]
    public async Task Two_rules_matching_at_the_same_index_prefer_the_longer_match()
    {
        // Both patterns start at the same index; the longer (later-ending) match
        // is the more specific verdict and must win regardless of rule order.
        const string shortFirst =
            @"{""matchRules"":[{""pattern"":""approve"",""edgeName"":""Approve""},{""pattern"":""approve with nits"",""edgeName"":""ApproveWithNits""}]}";
        const string longFirst =
            @"{""matchRules"":[{""pattern"":""approve with nits"",""edgeName"":""ApproveWithNits""},{""pattern"":""approve"",""edgeName"":""Approve""}]}";
        var output = NodeExecutionResult.Ok("verdict: approve with nits");

        var a = Assert.IsType<NodeOutcome.Success>(await LastOutcomeAsync(shortFirst, output));
        var b = Assert.IsType<NodeOutcome.Success>(await LastOutcomeAsync(longFirst, output));

        Assert.Equal("ApproveWithNits", a.EdgeName);
        Assert.Equal("ApproveWithNits", b.EdgeName);
    }

    [Fact]
    public async Task An_unparseable_pattern_is_skipped_and_the_other_rules_still_route()
    {
        // Legacy configs predate save-time pattern validation. A malformed rule
        // must not take down routing that used to work: it just never matches.
        const string config =
            @"{""matchRules"":[{""pattern"":""approve"",""edgeName"":""Approve""},{""pattern"":""[unclosed"",""edgeName"":""Broken""}]}";

        var outcome = await LastOutcomeAsync(config, NodeExecutionResult.Ok("verdict: approve"));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal(EdgeType.Custom, success.Edge);
        Assert.Equal("Approve", success.EdgeName);
    }

    [Fact]
    public async Task An_output_matching_only_an_unparseable_pattern_falls_through_to_OnSuccess()
    {
        var outcome = await LastOutcomeAsync(
            @"{""matchRules"":[{""pattern"":""[unclosed"",""edgeName"":""Broken""}]}",
            NodeExecutionResult.Ok("verdict: approve"));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal(EdgeType.OnSuccess, success.Edge);
        Assert.Null(success.EdgeName);
    }

    [Fact]
    public async Task Blank_and_edgeless_rules_are_skipped()
    {
        // A rule missing either half is unroutable and must not swallow the
        // match, even though its (empty) pattern would match anywhere.
        const string config =
            @"{""matchRules"":[{""pattern"":"""",""edgeName"":""Blank""},{""pattern"":""approve"",""edgeName"":""""},{""pattern"":""reject"",""edgeName"":""Reject""}]}";

        var outcome = await LastOutcomeAsync(config, NodeExecutionResult.Ok("reject then approve"));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal("Reject", success.EdgeName);
    }

    [Fact]
    public async Task Non_matching_output_falls_through_to_OnSuccess()
    {
        var outcome = await LastOutcomeAsync(TwoRuleConfig, NodeExecutionResult.Ok("all good, shipping it"));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal(EdgeType.OnSuccess, success.Edge);
        Assert.Null(success.EdgeName);
    }

    [Fact]
    public async Task Adapter_failure_routes_to_OnFailure()
    {
        var outcome = await LastOutcomeAsync(TwoRuleConfig, NodeExecutionResult.Fail("adapter blew up"));

        var fail = Assert.IsType<NodeOutcome.Fail>(outcome);
        // A failed step is attributed to its agent, which the node row records.
        Assert.NotNull(fail.Usage?.AiProvider);
        Assert.Equal(EdgeType.OnFailure, fail.Edge);
    }

    // ── Provider resolution by tag ──────────────────────────────────────────

    /// <summary>
    /// A registry that records the provider the executor resolved an adapter for,
    /// so a test can assert which provider actually won after any override.
    /// </summary>
    private static (IAgentAdapterRegistry registry, Func<AiProvider?> resolved) CapturingRegistry()
    {
        var adapter = new StubAdapter(NodeExecutionResult.Ok("done"));
        AiProvider? captured = null;
        var reg = new Mock<IAgentAdapterRegistry>();
        reg.Setup(r => r.GetTraits(It.IsAny<string?>())).Returns(AgentAdapterTraits.None);
        reg.Setup(r => r.ResolveForProvider(It.IsAny<AiProvider>()))
            .Returns((AiProvider p) => { captured = p; return () => adapter; });
        return (reg.Object, () => captured);
    }

    private static async Task<(AiProvider? resolved, NodeOutcome last)> RunAsync(
        IProviderStore store, string? nodeConfig, WorkItemView? workItem = null,
        IAiProviderConcurrencyTracker? concurrency = null)
    {
        var (registry, resolved) = CapturingRegistry();
        var sp = BuildServices(store, registry: registry, workItem: workItem, concurrency: concurrency);
        var ctx = BuildCtx(MakeNode(nodeConfig), MakeRun(), sp);

        NodeOutcome? last = null;
        await foreach (var o in new AINodeExecutor().ExecuteAsync(ctx))
            last = o;
        return (resolved(), last!);
    }

    private static WorkItemView WorkItem(RemoteAiProviderOverrideMode mode, Guid? overrideId) => new()
    {
        Id = "WI-1",
        AiProviderOverride = mode,
        AiProviderOverrideId = overrideId,
    };

    private static AiProvider Provider(string name) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Type = "stub",
        Model = "m",
        Parallelism = 1,
        CreatedAt = DateTime.UtcNow,
    };

    [Theory]
    [MemberData(nameof(AiNodeProviderResolutionScenarios.WiringCases), MemberType = typeof(AiNodeProviderResolutionScenarios))]
    public async Task Runs_on_the_provider_the_tag_default_and_override_rules_pick(
        string nodeConfig, RemoteAiProviderOverrideMode mode, bool overrideTargetSet, string expected)
    {
        using var db = new TestDb();
        var seeded = await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers);

        var (resolved, last) = await RunAsync(
            db.Providers,
            seeded.Expand(nodeConfig),
            WorkItem(mode, overrideTargetSet ? seeded.Bravo.Id : null));

        Assert.IsType<NodeOutcome.Success>(last);
        Assert.Equal(expected, resolved?.Name);
    }

    [Theory]
    [MemberData(nameof(AiNodeProviderResolutionScenarios.NoDefaultWiringCases), MemberType = typeof(AiNodeProviderResolutionScenarios))]
    public async Task With_no_default_provider_an_applicable_override_still_picks_the_provider(
        string nodeConfig, RemoteAiProviderOverrideMode mode, bool overrideTargetSet, string expected)
    {
        using var db = new TestDb();
        var seeded = await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers, withDefault: false);
        var workItem = WorkItem(mode, overrideTargetSet ? seeded.Bravo.Id : null);
        var target = seeded.ByName(expected);

        var (resolved, last) = await RunAsync(db.Providers, nodeConfig, workItem, new AiProviderConcurrencyTracker());

        Assert.IsType<NodeOutcome.Success>(last);
        Assert.Equal(expected, resolved?.Name);

        // The slot claimed is the chosen provider's: with it full, the node waits.
        var targetFull = new AiProviderConcurrencyTracker();
        Assert.True(targetFull.TryEnter(target.Slot()));
        var (_, waited) = await RunAsync(db.Providers, nodeConfig, workItem, targetFull);
        var waiting = Assert.IsType<NodeOutcome.WaitingIld>(waited);
        Assert.Contains(expected, waiting.Reason);
    }

    [Fact]
    public async Task A_legacy_provider_id_does_not_rescue_a_node_when_there_is_no_default()
    {
        using var db = new TestDb();
        var legacy = Provider("legacy");
        await db.Providers.CreateWithAgentAsync(legacy);

        var (resolved, last) = await RunAsync(db.Providers, $@"{{""aiProviderId"":""{legacy.Id}""}}");

        Assert.Null(resolved);
        var fail = Assert.IsType<NodeOutcome.Fail>(last);
        Assert.Contains("no default agent", fail.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Override_target_provider_not_found_fails_the_node()
    {
        using var db = new TestDb();
        await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers);
        var missingId = Guid.NewGuid();

        var (_, last) = await RunAsync(
            db.Providers, @"{}", WorkItem(RemoteAiProviderOverrideMode.OverrideAll, missingId));

        var fail = Assert.IsType<NodeOutcome.Fail>(last);
        Assert.Equal(EdgeType.OnFailure, fail.Edge);
        Assert.Contains("agent override names a deleted agent", fail.Reason);
    }

    [Fact]
    public async Task A_tag_moved_or_removed_between_runs_takes_effect_on_the_next_run()
    {
        using var db = new TestDb();
        var dflt = Provider("dflt");
        var first = Provider("first");
        var second = Provider("second");
        await db.Providers.CreateWithAgentAsync(dflt, isDefault: true);
        await db.Providers.CreateWithAgentAsync(first, ["Fast"]);
        await db.Providers.CreateWithAgentAsync(second);
        const string config = @"{""aiProviderTag"":""fast""}";

        Assert.Equal("first", (await RunAsync(db.Providers, config)).resolved?.Name);

        // The edit arrives the way the API makes it: another context, same database.
        await using (var api = db.Fresh())
        {
            var apiStore = new ProviderStore(api);
            var loaded = (await apiStore.GetAiAgentByIdAsync(second.Id))!;
            await apiStore.UpdateAiAgentAsync(loaded, ["FAST"]);
        }
        Assert.Equal("second", (await RunAsync(db.Providers, config)).resolved?.Name);

        await using (var api = db.Fresh())
        {
            var apiStore = new ProviderStore(api);
            var loaded = (await apiStore.GetAiAgentByIdAsync(second.Id))!;
            await apiStore.UpdateAiAgentAsync(loaded, []);
        }
        Assert.Equal("dflt", (await RunAsync(db.Providers, config)).resolved?.Name);
    }

    // ── Concurrency is claimed against the resolved provider ────────────────
    //
    // The slot is taken from the provider the node actually runs on — the tag's
    // holder, or the override target when the override applies. This is the
    // backstop behind RemoteWorkItemCoordinator's resume peek.

    [Fact]
    public async Task Waits_when_the_tagged_provider_is_at_capacity_though_the_default_is_free()
    {
        using var db = new TestDb();
        var seeded = await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers);
        var tracker = new AiProviderConcurrencyTracker();
        Assert.True(tracker.TryEnter(seeded.Alpha.Slot()));

        var (_, last) = await RunAsync(
            db.Providers, @"{""aiProviderTag"":""QA""}", concurrency: tracker);

        var waiting = Assert.IsType<NodeOutcome.WaitingIld>(last);
        Assert.Contains(seeded.Alpha.Name, waiting.Reason);
        Assert.True(tracker.HasCapacity(seeded.Dflt.Slot()));
    }

    [Fact]
    public async Task Waits_when_the_override_target_is_at_capacity_though_the_tagged_provider_is_free()
    {
        using var db = new TestDb();
        var seeded = await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers);
        var tracker = new AiProviderConcurrencyTracker();
        Assert.True(tracker.TryEnter(seeded.Bravo.Slot()));

        var (_, last) = await RunAsync(
            db.Providers, @"{""aiProviderTag"":""QA""}",
            WorkItem(RemoteAiProviderOverrideMode.OverrideAll, seeded.Bravo.Id), tracker);

        var waiting = Assert.IsType<NodeOutcome.WaitingIld>(last);
        Assert.Contains(seeded.Bravo.Name, waiting.Reason);
        Assert.True(tracker.HasCapacity(seeded.Alpha.Slot()));
    }

    [Fact]
    public async Task Runs_when_the_override_target_is_free_though_the_tagged_provider_is_at_capacity()
    {
        using var db = new TestDb();
        var seeded = await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers);
        var tracker = new AiProviderConcurrencyTracker();
        Assert.True(tracker.TryEnter(seeded.Alpha.Slot()));

        var (resolved, last) = await RunAsync(
            db.Providers, @"{""aiProviderTag"":""QA""}",
            WorkItem(RemoteAiProviderOverrideMode.OverrideAll, seeded.Bravo.Id), tracker);

        Assert.IsNotType<NodeOutcome.WaitingIld>(last);
        Assert.Equal(seeded.Bravo.Id, resolved!.Id);
        // The override's slot was claimed and released around the adapter call.
        Assert.True(tracker.HasCapacity(seeded.Bravo.Slot()));
    }

    [Theory]
    [MemberData(nameof(AiNodeProviderResolutionScenarios.LimitCases), MemberType = typeof(AiNodeProviderResolutionScenarios))]
    public async Task Waits_when_either_limit_is_full(
        int providerLimit, int? agentLimit, int siblingRunning, int ownRunning, bool waits)
    {
        using var db = new TestDb();
        var tracker = await AiNodeProviderResolutionScenarios.SeedLimitsAsync(db.Providers, providerLimit, agentLimit, siblingRunning, ownRunning);

        var (_, last) = await RunAsync(db.Providers, "{}", concurrency: tracker);

        Assert.Equal(waits, last is NodeOutcome.WaitingIld);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_slots_are_released_after_a_failed_launch(bool throws)
    {
        using var db = new TestDb();
        var tracker = await AiNodeProviderResolutionScenarios.SeedLimitsAsync(db.Providers, providerLimit: 1, agentLimit: 1, siblingRunning: 0, ownRunning: 0);
        var adapter = new Mock<IAgentAdapter>();
        var launch = adapter.Setup(a => a.ExecuteAsync(It.IsAny<AgentExecutionContext>()));
        if (throws) launch.ThrowsAsync(new InvalidOperationException("boom"));
        else launch.ReturnsAsync(NodeExecutionResult.Fail("boom"));
        var registry = Mock.Of<IAgentAdapterRegistry>(r =>
            r.ResolveForProvider(It.IsAny<AiProvider>()) == (Func<IAgentAdapter>)(() => adapter.Object)).WithDeclaredTraits();

        var own = AiSlot.For((await db.Providers.GetDefaultAiAgentAsync())!);

        var freedWithTheFailure = false;
        await foreach (var o in new AINodeExecutor().ExecuteAsync(BuildCtx(MakeNode("{}"), MakeRun(), BuildServices(db.Providers, registry: registry, concurrency: tracker))))
        {
            // Freed by the end of the launch, so the next node can claim it while this one is still being routed.
            if (o is NodeOutcome.Fail) freedWithTheFailure = tracker.HasCapacity(own);
        }

        Assert.True(freedWithTheFailure);
    }

    [Fact]
    public async Task Both_slots_are_released_when_the_prompt_cannot_be_rendered()
    {
        using var db = new TestDb();
        var tracker = await AiNodeProviderResolutionScenarios.SeedLimitsAsync(db.Providers, providerLimit: 1, agentLimit: 1, siblingRunning: 0, ownRunning: 0);
        var rendering = new Mock<IPromptRenderingService>();
        rendering.Setup(r => r.RenderAsync(It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<WorkItemView>(), It.IsAny<string?>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        var sp = BuildServices(db.Providers, registry: RegistryReturning(NodeExecutionResult.Ok("done")), concurrency: tracker, rendering: rendering.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in new AINodeExecutor().ExecuteAsync(BuildCtx(MakeNode("{}"), MakeRun(), sp))) { }
        });

        Assert.True(tracker.HasCapacity(AiSlot.For((await db.Providers.GetDefaultAiAgentAsync())!)));
    }

    // The engine drops the node here when the run was stopped or paused meanwhile.
    [Fact]
    public async Task Both_slots_are_released_when_the_node_is_abandoned_before_its_launch()
    {
        using var db = new TestDb();
        var tracker = await AiNodeProviderResolutionScenarios.SeedLimitsAsync(db.Providers, providerLimit: 1, agentLimit: 1, siblingRunning: 0, ownRunning: 0);
        var own = AiSlot.For((await db.Providers.GetDefaultAiAgentAsync())!);
        var sp = BuildServices(db.Providers, registry: RegistryReturning(NodeExecutionResult.Ok("done")), concurrency: tracker);

        await using (var outcomes = new AINodeExecutor().ExecuteAsync(BuildCtx(MakeNode("{}"), MakeRun(), sp)).GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.True(await outcomes.MoveNextAsync());
            Assert.IsType<NodeOutcome.NodeStarting>(outcomes.Current);
            Assert.False(tracker.HasCapacity(own));
        }

        Assert.True(tracker.HasCapacity(own));
    }

    [Fact]
    public async Task An_agents_own_settings_reach_the_launch_its_name_is_recorded_and_the_provider_is_left_alone()
    {
        using var db = new TestDb();
        const string config = @"{""extraArgs"":""--effort high""}";
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "Claude", Type = "stub", Settings = """{"model":"sonnet"}""", Config = config };
        var agent = provider.Agent(isDefault: true);
        agent.Name = "Opus";
        agent.Settings = """{"model":"opus"}""";
        agent.ExtraArgs = "--verbose";
        await db.Providers.CreateAiProviderAsync(provider, agent);
        var adapter = new CapturingAdapter();
        var registry = Mock.Of<IAgentAdapterRegistry>(r =>
            r.ResolveForProvider(It.IsAny<AiProvider>()) == (Func<IAgentAdapter>)(() => adapter)).WithDeclaredTraits();

        NodeOutcome? last = null;
        await foreach (var o in new AINodeExecutor().ExecuteAsync(BuildCtx(MakeNode("{}"), MakeRun(), BuildServices(db.Providers, registry: registry))))
            last = o;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var launched = adapter.Seen!.Provider;
        Assert.Equal((provider.Id, "Claude", "opus"), (launched.Id, launched.Name, launched.Model));
        Assert.Contains("--effort high --verbose", launched.Config);
        Assert.Equal("Opus", Assert.IsType<NodeOutcome.Success>(last).Usage!.AiProvider);
        await using var fresh = db.Fresh();
        var stored = fresh.AiProviders.Single();
        Assert.Equal(("""{"model":"sonnet"}""", config), (stored.Settings, stored.Config));
    }

    [Fact]
    public async Task A_match_rule_routes_to_an_output_hidden_from_the_person_answering()
    {
        const string config =
            @"{""matchRules"":[{""pattern"":""reject"",""edgeName"":""Reject""}],""outputs"":[{""name"":""Reject"",""visible"":false},{""name"":""OnSuccess"",""visible"":false}]}";

        var outcome = await LastOutcomeAsync(config, NodeExecutionResult.Ok("I REJECT this"));

        var success = Assert.IsType<NodeOutcome.Success>(outcome);
        Assert.Equal(EdgeType.Custom, success.Edge);
        Assert.Equal("Reject", success.EdgeName);
    }
}
