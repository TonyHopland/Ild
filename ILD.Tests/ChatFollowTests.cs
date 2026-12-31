using ILD.Tests.Fakes;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>
/// A chat follows work items and is woken when their run changes (ADR-0043): what it may follow, how a change becomes a queued
/// wake-up, when a follow ends, and how the queue is delivered as turns.
/// </summary>
public sealed class ChatFollowTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly Mock<IChatNotifier> _notifier = new();
    private readonly Dictionary<string, WorkItemView> _items = new();
    private readonly string _scratchRoot = Path.Combine(Path.GetTempPath(), "ild-chat-follow-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _db.Dispose();
        try { if (Directory.Exists(_scratchRoot)) Directory.Delete(_scratchRoot, true); } catch { }
    }

    private Mock<IWorkItemManager> WorkItems()
    {
        var workItems = new Mock<IWorkItemManager>();
        workItems.Setup(w => w.GetWorkItemAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => _items.GetValueOrDefault(id));
        return workItems;
    }

    private WorkItemView Item(string id, RemoteWorkItemStatus status = RemoteWorkItemStatus.Running, Guid? createdByChat = null)
        => _items[id] = new WorkItemView { Id = id, Title = $"Title {id}", Status = status, CreatedByChatSessionId = createdByChat };

    private ChatFollowService Follows(AppDbContext? context = null)
    {
        var ctx = context ?? _db.Context;
        return new ChatFollowService(ctx, WorkItems().Object, Policy(ctx), _notifier.Object, NullLogger<ChatFollowService>.Instance);
    }

    private ChatService Chats(AppDbContext? context = null)
    {
        var ctx = context ?? _db.Context;
        var registry = Mock.Of<IAgentAdapterRegistry>(r =>
            r.ResolveForProvider(It.IsAny<AiProvider>()) == (Func<IAgentAdapter>)(() => null!)).WithDeclaredTraits();
        return new ChatServiceBuilder(_db)
        {
            Context = ctx,
            Registry = registry,
            Notifier = _notifier.Object,
            Options = new ChatOptions { ScratchRoot = _scratchRoot },
            WorkItems = WorkItems().Object,
            Follows = Follows(ctx),
        }.Build();
    }

    private static ActorPermissions With(ActorScope scope)
    {
        var permissions = ActorPermissions.ForNewChat();
        permissions.Scope = scope;
        return permissions;
    }

    private ActorPolicy Policy(AppDbContext ctx)
    {
        var workItems = WorkItems().Object;
        return new ActorPolicy(ctx, new AgentSessionResolver(ctx, _db.LoopRuns, workItems, TestActors.Instance), workItems);
    }

    private async Task<Guid> SeedChatAsync(ActorScope scope, params string[] listed)
    {
        var provider = new AiProvider
        {
            Id = Guid.NewGuid(), Name = "p1", Type = "claude-code", BaseUrl = "http://localhost", Model = "m",
            Parallelism = 1, CreatedAt = DateTime.UtcNow,
        };
        _db.Context.AiAgents.Add(provider.Agent());
        await _db.Context.SaveChangesAsync(Ct);
        foreach (var id in listed) Item(id);
        return (await Chats().StartAsync("alice", provider.Id, false, With(scope), listed, false, Ct)).Id;
    }

    private List<string> Followed(Guid chat)
    {
        using var ctx = _db.Fresh();
        return ctx.ChatFollowedWorkItems.Where(f => f.ChatSessionId == chat).Select(f => f.WorkItemId).OrderBy(i => i).ToList();
    }

    private List<ChatWakeUp> WakeUps(Guid? chat = null)
    {
        using var ctx = _db.Fresh();
        return ctx.ChatWakeUps.AsNoTracking().Where(w => chat == null || w.ChatSessionId == chat).OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).ToList();
    }

    private static WorkItemChange Parked(string id, string node = "Review", string prompt = "Is the plan right?")
        => new(id, Guid.NewGuid(), WorkItemChangeKind.Parked, "Human input needed", node, "Human", prompt, ["Approve", "Rework"]);

    [Fact]
    public async Task A_run_of_another_server_ending_leaves_the_follow_of_the_item_with_its_number_here()
    {
        await _db.Settings.UpsertAsync(LoopRun.ServerIdSetting, Guid.NewGuid().ToString(), Ct);
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        var run = await TestRuns.SeedAsync(_db);
        await _db.Context.LoopRuns.Where(r => r.Id == run).ExecuteUpdateAsync(s => s.SetProperty(r => r.ServerId, Guid.NewGuid()), Ct);

        await Follows().RecordAsync(new WorkItemChange("WI-1", run, WorkItemChangeKind.Completed, "Run completed"), Ct);

        Assert.Equal(["WI-1"], Followed(chat));
        Assert.Empty(WakeUps(chat));
    }

    // ---- Requests ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_chat_is_told_how_its_request_came_out_even_when_it_follows_nothing_and_no_other_chat_is()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        var bystander = await SeedChatAsync(ActorScope.All);
        var request = Guid.NewGuid();

        await Follows().RecordAsync(new WorkItemChange(
            "WI-1", null, WorkItemChangeKind.RequestDecided, "Not now",
            RequestId: request, RequestKind: "merge", RequestState: "rejected", RequestChatSessionId: chat), Ct);

        var wakeUp = Assert.Single(WakeUps(chat));
        Assert.Empty(WakeUps(bystander));
        var text = ChatWakeUpText.Render([wakeUp]);
        Assert.Contains($"a person rejected your request {request} (merge)", text);
        Assert.Contains("Reason: Not now", text);
        Assert.Empty(Followed(chat));
    }

    [Theory]
    [InlineData("approved", "a person approved your request")]
    [InlineData("stale", "is stale and nothing was done")]
    public async Task A_wake_up_for_an_approved_or_stale_request_says_so(string state, string expected)
    {
        var chat = await SeedChatAsync(ActorScope.All);

        await Follows().RecordAsync(new WorkItemChange(
            "WI-1", null, WorkItemChangeKind.RequestDecided, "The link changed.",
            RequestId: Guid.NewGuid(), RequestKind: "issueComment", RequestState: state, RequestOutcome: "https://example.test/c/1", RequestChatSessionId: chat), Ct);

        Assert.Contains(expected, ChatWakeUpText.Render(WakeUps(chat)));
    }

    // ---- What a chat may follow ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_chat_at_level_3_follows_any_item_and_following_twice_is_one_follow()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");

        Assert.True((await Follows().FollowAsync(chat, "WI-1", Ct)).Followed);
        Assert.True((await Follows().FollowAsync(chat, "WI-1", Ct)).Followed);

        Assert.Equal(["WI-1"], Followed(chat));
        var listed = Assert.Single(await Follows().ListAsync(chat, Ct));
        Assert.Equal(("WI-1", "Title WI-1", "Running"), (listed.WorkItemId, listed.Title, listed.Status));
    }

    [Fact]
    public async Task A_chat_with_its_scope_on_own_follows_an_item_it_created_is_woken_by_it_and_follows_no_other()
    {
        var chat = await SeedChatAsync(ActorScope.Own);
        Item("WI-own", createdByChat: chat);
        Item("WI-other");

        Assert.True((await Follows().FollowAsync(chat, "WI-own", Ct)).Followed);
        Assert.Equal(ChatFollowOutcome.NotCovered, (await Follows().FollowAsync(chat, "WI-other", Ct)).Outcome);
        await Follows().RecordAsync(Parked("WI-own"), Ct);

        Assert.Equal(["WI-own"], Followed(chat));
        Assert.Equal("WI-own", Assert.Single(WakeUps(chat)).WorkItemId);
    }

    [Fact]
    public async Task A_chat_with_its_scope_on_selected_follows_its_own_and_its_listed_items_only()
    {
        var chat = await SeedChatAsync(ActorScope.Selected, "WI-listed");
        Item("WI-own", createdByChat: chat);
        Item("WI-other");

        Assert.True((await Follows().FollowAsync(chat, "WI-listed", Ct)).Followed);
        Assert.True((await Follows().FollowAsync(chat, "WI-own", Ct)).Followed);
        Assert.Equal(ChatFollowOutcome.NotCovered, (await Follows().FollowAsync(chat, "WI-other", Ct)).Outcome);

        Assert.Equal(["WI-listed", "WI-own"], Followed(chat));
    }

    [Fact]
    public async Task An_item_that_is_done_or_unknown_cannot_be_followed()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-done", RemoteWorkItemStatus.Done);

        Assert.Equal(ChatFollowOutcome.ItemDone, (await Follows().FollowAsync(chat, "WI-done", Ct)).Outcome);
        Assert.Equal(ChatFollowOutcome.ItemNotFound, (await Follows().FollowAsync(chat, "WI-nope", Ct)).Outcome);
        Assert.Equal(ChatFollowOutcome.ChatNotFound, (await Follows().FollowAsync(Guid.NewGuid(), "WI-done", Ct)).Outcome);
        Assert.Empty(Followed(chat));
    }

    // ---- From a change to a wake-up -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(WorkItemChangeKind.Parked)]
    [InlineData(WorkItemChangeKind.Failed)]
    public async Task A_park_or_a_failure_of_a_followed_item_queues_a_wake_up_for_each_follower(WorkItemChangeKind kind)
    {
        var chat = await SeedChatAsync(ActorScope.All);
        var other = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        Item("WI-2");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        await Follows().FollowAsync(other, "WI-1", Ct);
        await Follows().FollowAsync(other, "WI-2", Ct);

        await Follows().RecordAsync(Parked("WI-1") with { Kind = kind }, Ct);

        var wakeUps = WakeUps();
        Assert.Equal(2, wakeUps.Count);
        Assert.All(wakeUps, w => { Assert.Equal("WI-1", w.WorkItemId); Assert.Equal(kind.ToString(), w.Kind); Assert.Null(w.DeliveredTurnId); });
        Assert.Equal(new[] { chat, other }.Order(), wakeUps.Select(w => w.ChatSessionId).Order());
        Assert.Contains("\"Review\"", wakeUps[0].Payload);
        // The item goes on: the follow stays.
        Assert.Equal(["WI-1"], Followed(chat));
    }

    [Fact]
    public async Task A_finished_ci_run_wakes_a_follower_and_keeps_the_follow()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);

        await Follows().RecordAsync(new WorkItemChange("WI-1", Guid.NewGuid(), WorkItemChangeKind.PrChecksFinished, "CI passed",
            PrUrl: "https://github.com/team/repo/pull/7", HeadSha: "aaa", Ci: RemotePrCiStatus.Passed), Ct);

        Assert.Equal("PrChecksFinished", Assert.Single(WakeUps()).Kind);
        Assert.Equal(["WI-1"], Followed(chat));
    }

    /// <summary>The real policy, which deletes the chat it was first asked about when it is asked about a second one.</summary>
    private sealed class DeletingFirstAskedPolicy(TestDb db, IActorPolicy inner) : IActorPolicy
    {
        private Guid? _first;

        public async Task<bool> InScopeAsync(AgentCaller caller, ActorPermissions permissions, WorkItemView item)
        {
            if (_first is null) _first = caller.ChatSessionId;
            else
            {
                await using var ctx = db.Fresh();
                await ctx.ChatSessions.Where(c => c.Id == _first).ExecuteDeleteAsync();
            }
            return await inner.InScopeAsync(caller, permissions, item);
        }

        public Task<ActorPermissions?> PermissionsOfAsync(AgentCaller caller) => inner.PermissionsOfAsync(caller);

        public Task<bool> OverridesItemPermissionsAsync(AgentCaller caller) => inner.OverridesItemPermissionsAsync(caller);

        public Task<ActorDecision> DecideAsync(AgentCaller caller, ActorAction action, WorkItemView? item = null) => inner.DecideAsync(caller, action, item);

        public Task<ActorDecision> DecideDirectAsync(AgentCaller caller, string workItemId, bool takingBackOwnWrite = false, WorkItemView? known = null) => inner.DecideDirectAsync(caller, workItemId, takingBackOwnWrite, known);

        public Task<ActorDecision> DecideAsync(AgentCaller caller, ActorAction action, string workItemId) => inner.DecideAsync(caller, action, workItemId);

        public Task<string?> ReadRefusalAsync(AgentCaller caller, ActorRead read, string workItemId) => inner.ReadRefusalAsync(caller, read, workItemId);

        public Task<string?> ReadRefusalAsync(AgentCaller caller, ActorRead read, WorkItemView item) => inner.ReadRefusalAsync(caller, read, item);
    }

    [Fact]
    public async Task A_follower_deleted_while_its_wake_up_is_being_queued_costs_the_other_followers_nothing()
    {
        var first = await SeedChatAsync(ActorScope.All);
        var second = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(first, "WI-1", Ct);
        await Follows().FollowAsync(second, "WI-1", Ct);
        var service = new ChatFollowService(_db.Context, WorkItems().Object, new DeletingFirstAskedPolicy(_db, Policy(_db.Context)), _notifier.Object, NullLogger<ChatFollowService>.Instance);

        await service.RecordAsync(Parked("WI-1"), Ct);

        await using var ctx = _db.Fresh();
        var survivor = Assert.Single(await ctx.ChatSessions.Select(c => c.Id).Where(c => c == first || c == second).ToListAsync(Ct));
        Assert.Equal(survivor, Assert.Single(WakeUps()).ChatSessionId);
    }

    [Fact]
    public async Task A_completion_queues_the_final_wake_up_and_ends_the_follow()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);

        await Follows().RecordAsync(new WorkItemChange("WI-1", Guid.NewGuid(), WorkItemChangeKind.Completed, "Run completed"), Ct);

        Assert.Equal("Completed", Assert.Single(WakeUps()).Kind);
        Assert.Empty(Followed(chat));
    }

    [Fact]
    public async Task A_move_to_Done_made_with_a_run_that_had_already_ended_ends_the_follow_and_tells_the_chat()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);

        await Follows().RecordAsync(new WorkItemChange("WI-1", Guid.NewGuid(), WorkItemChangeKind.StatusChanged, Status: RemoteWorkItemStatus.Done), Ct);

        Assert.Equal("StatusChanged", Assert.Single(WakeUps()).Kind);

        var other = await SeedChatAsync(ActorScope.All);
        await Follows().FollowAsync(other, "WI-1", Ct);
        await Follows().RecordAsync(new WorkItemChange("WI-1", null, WorkItemChangeKind.StatusChanged, Status: RemoteWorkItemStatus.Done), Ct);

        Assert.Equal(2, WakeUps().Count);
        Assert.Empty(Followed(other));
        Assert.Empty(Followed(chat));
    }

    [Fact]
    public async Task A_completion_followed_by_the_move_to_Done_tells_the_chat_once()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        var run = Guid.NewGuid();

        await Follows().RecordAsync(new WorkItemChange("WI-1", run, WorkItemChangeKind.Completed, "Run completed"), Ct);
        await Follows().RecordAsync(new WorkItemChange("WI-1", run, WorkItemChangeKind.StatusChanged, Status: RemoteWorkItemStatus.Done), Ct);

        Assert.Equal("Completed", Assert.Single(WakeUps()).Kind);
    }

    [Fact]
    public async Task A_chat_is_not_woken_by_a_change_it_made_itself_but_another_follower_is()
    {
        var actor = await SeedChatAsync(ActorScope.All);
        var bystander = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(actor, "WI-1", Ct);
        await Follows().FollowAsync(bystander, "WI-1", Ct);

        await Follows().RecordAsync(new WorkItemChange("WI-1", null, WorkItemChangeKind.StatusChanged, Status: RemoteWorkItemStatus.Backlog, ActorChatSessionId: actor), Ct);

        Assert.Equal(bystander, Assert.Single(WakeUps()).ChatSessionId);
        Assert.Equal(["WI-1"], Followed(actor));
    }

    [Fact]
    public async Task A_follow_made_as_the_item_reaches_Done_or_is_deleted_is_ended()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        var workItems = WorkItems();
        workItems.SetupSequence(w => w.GetWorkItemAsync("WI-1"))
            .ReturnsAsync(_items["WI-1"])
            .ReturnsAsync(new WorkItemView { Id = "WI-1", Title = "Title WI-1", Status = RemoteWorkItemStatus.Done });
        var service = new ChatFollowService(_db.Context, workItems.Object, Policy(_db.Context), _notifier.Object, NullLogger<ChatFollowService>.Instance);

        var result = await service.FollowAsync(chat, "WI-1", Ct);

        Assert.Equal(ChatFollowOutcome.ItemDone, result.Outcome);
        Assert.Empty(Followed(chat));
    }

    [Fact]
    public async Task A_status_change_wakes_the_chat_unless_the_run_already_tells_it()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);

        foreach (var status in new[] { RemoteWorkItemStatus.Running, RemoteWorkItemStatus.HumanFeedback })
            await Follows().RecordAsync(new WorkItemChange("WI-1", null, WorkItemChangeKind.StatusChanged, Status: status), Ct);
        Assert.Empty(WakeUps());
        Assert.Equal(["WI-1"], Followed(chat));

        await Follows().RecordAsync(new WorkItemChange("WI-1", null, WorkItemChangeKind.StatusChanged, Status: RemoteWorkItemStatus.Backlog), Ct);

        Assert.Equal("StatusChanged", Assert.Single(WakeUps()).Kind);
    }

    [Fact]
    public async Task The_feed_hands_a_published_change_to_the_recorder_which_queues_it()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        var services = new ServiceCollection().AddScoped<IChatFollowService>(_ => Follows()).BuildServiceProvider();
        var feed = new WorkItemChangeFeed();
        var recorder = new ChatFollowRecorder(feed, services.GetRequiredService<IServiceScopeFactory>());
        await recorder.StartAsync(Ct);

        await feed.PublishAsync(Parked("WI-1"));
        Assert.Single(WakeUps());

        await recorder.StopAsync(Ct);
        await feed.PublishAsync(Parked("WI-1"));
        Assert.Single(WakeUps());
    }

    // ---- When a follow ends -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Narrowing_the_scope_ends_the_follows_it_no_longer_covers_with_the_wake_ups_not_yet_delivered()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        await Follows().RecordAsync(Parked("WI-1"), Ct);
        Assert.Single(WakeUps());

        await Chats().UpdateSettingsAsync("alice", chat, new ChatSettingsUpdate(new ActorPermissionsPatch(Scope: ActorScope.Own)), Ct);

        Assert.Empty(Followed(chat));
        Assert.Empty(WakeUps());
    }

    [Fact]
    public async Task Narrowing_to_selected_keeps_the_follows_of_items_still_covered_and_removing_an_item_from_the_list_ends_its_follow()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-listed");
        Item("WI-other");
        await Follows().FollowAsync(chat, "WI-listed", Ct);
        await Follows().FollowAsync(chat, "WI-other", Ct);
        await Chats().UpdateSettingsAsync("alice", chat, new ChatSettingsUpdate(null, null, ["WI-listed"], null), Ct);

        await Chats().UpdateSettingsAsync("alice", chat, new ChatSettingsUpdate(new ActorPermissionsPatch(Scope: ActorScope.Selected)), Ct);
        Assert.Equal(["WI-listed"], Followed(chat));

        await Chats().UpdateSettingsAsync("alice", chat, new ChatSettingsUpdate(null, null, null, ["WI-listed"]), Ct);
        Assert.Empty(Followed(chat));
    }

    [Fact]
    public async Task A_change_after_the_scope_was_narrowed_ends_the_follow_instead_of_waking_the_chat()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        await _db.Context.ChatSessions.Where(c => c.Id == chat)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Permissions.Scope, ActorScope.Own), Ct);

        await Follows().RecordAsync(Parked("WI-1"), Ct);

        Assert.Empty(WakeUps());
        Assert.Empty(Followed(chat));
    }

    [Fact]
    public async Task Unfollowing_ends_the_follow_and_drops_what_was_queued_and_deleting_the_chat_removes_both()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        var doomed = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        await Follows().FollowAsync(doomed, "WI-1", Ct);
        await Follows().RecordAsync(Parked("WI-1"), Ct);
        Assert.Equal(2, WakeUps().Count);

        Assert.True(await Follows().UnfollowAsync(chat, "WI-1", Ct));
        Assert.False(await Follows().UnfollowAsync(chat, "WI-1", Ct));
        Assert.Empty(Followed(chat));
        Assert.Empty(WakeUps(chat));

        await _db.Context.ChatSessions.Where(c => c.Id == doomed).ExecuteDeleteAsync(Ct);
        Assert.Empty(Followed(doomed));
        Assert.Empty(WakeUps());
    }

    [Fact]
    public async Task A_deleted_item_wakes_its_followers_but_the_actor_and_ends_the_follows_without_reading_it()
    {
        var actor = await SeedChatAsync(ActorScope.All);
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(actor, "WI-1", Ct);
        await Follows().FollowAsync(chat, "WI-1", Ct);
        var unread = new Mock<IWorkItemManager>(MockBehavior.Strict);
        var service = new ChatFollowService(_db.Context, unread.Object, Policy(_db.Context), _notifier.Object, NullLogger<ChatFollowService>.Instance);

        await service.RecordAsync(new WorkItemChange("WI-1", null, WorkItemChangeKind.Deleted, "Work item deleted", ActorChatSessionId: actor), Ct);

        var wakeUp = Assert.Single(WakeUps());
        Assert.Equal((chat, "Deleted"), (wakeUp.ChatSessionId, wakeUp.Kind));
        Assert.Contains("was deleted", ChatWakeUpText.Render([wakeUp]));
        Assert.Empty(Followed(chat));
        Assert.Empty(Followed(actor));
    }

    [Theory]
    [InlineData(WorkItemChangeKind.Deleted, null)]
    [InlineData(WorkItemChangeKind.StatusChanged, RemoteWorkItemStatus.Done)]
    public async Task A_deleted_or_done_item_leaves_the_selected_list_of_a_chat_and_a_grant_and_no_other(WorkItemChangeKind kind, RemoteWorkItemStatus? status)
    {
        var chat = await SeedChatAsync(ActorScope.Selected, "WI-1", "WI-2");
        var grant = Guid.NewGuid();
        _db.Context.ExternalAgentGrants.Add(new ExternalAgentGrant
        {
            Id = grant, Name = "g", TokenHash = "h", CreatedBy = "ada", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = ActorPermissions.AllOff(),
        });
        _db.Context.ActorSelectedWorkItems.Add(new ActorSelectedWorkItem { Id = Guid.NewGuid(), ExternalAgentGrantId = grant, WorkItemId = "WI-1", AddedAt = DateTime.UtcNow });
        await _db.Context.SaveChangesAsync(Ct);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        if (status is { } reached) Item("WI-1", reached);
        _notifier.Invocations.Clear();

        await Follows().RecordAsync(new WorkItemChange("WI-1", null, kind, Status: status), Ct);

        Assert.Equal(["WI-2"], Selected());
        Assert.Equal(chat, Assert.Single(WakeUps()).ChatSessionId);
        Assert.Empty(Followed(chat));
        _notifier.Verify(n => n.SettingsChangedAsync("alice", chat), Times.Once);
    }

    [Fact]
    public async Task The_sweep_takes_done_items_off_the_selected_lists_and_keeps_running_and_unreadable_ones()
    {
        await SeedChatAsync(ActorScope.Selected, "WI-done", "WI-running", "WI-unreadable");
        Item("WI-done", RemoteWorkItemStatus.Done);
        Item("WI-running");
        var workItems = WorkItems();
        workItems.Setup(w => w.GetWorkItemAsync("WI-unreadable")).ThrowsAsync(new HttpRequestException("unreachable"));
        var service = new ChatFollowService(_db.Context, workItems.Object, Policy(_db.Context), _notifier.Object, NullLogger<ChatFollowService>.Instance);

        await service.DropDoneSelectedAsync(Ct);

        Assert.Equal(["WI-running", "WI-unreadable"], Selected());
    }

    private List<string> Selected()
        => _db.Context.ActorSelectedWorkItems.AsNoTracking().Select(i => i.WorkItemId).OrderBy(i => i).ToList();

    [Fact]
    public async Task A_timeout_reading_an_item_keeps_its_follow_and_an_item_taken_off_the_list_loses_its_follow()
    {
        var chat = await SeedChatAsync(ActorScope.Selected, "WI-1", "WI-2");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        await Follows().FollowAsync(chat, "WI-2", Ct);
        var workItems = WorkItems();
        workItems.Setup(w => w.GetWorkItemAsync("WI-1")).ThrowsAsync(new TaskCanceledException("timeout"));
        await _db.Context.ActorSelectedWorkItems.Where(i => i.WorkItemId == "WI-2").ExecuteDeleteAsync(Ct);
        var service = new ChatFollowService(_db.Context, workItems.Object, Policy(_db.Context), _notifier.Object, NullLogger<ChatFollowService>.Instance);
        _notifier.Invocations.Clear();

        Assert.Equal(1, await service.DropUncoveredAsync(chat, Ct));

        Assert.Equal(["WI-1"], Followed(chat));
        _notifier.Verify(n => n.SettingsChangedAsync("alice", chat), Times.Once);
    }

    [Fact]
    public async Task A_drop_to_own_keeps_only_the_follows_of_items_the_chat_created()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-own", createdByChat: chat);
        Item("WI-other");
        await Follows().FollowAsync(chat, "WI-own", Ct);
        await Follows().FollowAsync(chat, "WI-other", Ct);
        await _db.Context.ChatSessions.Where(c => c.Id == chat).ExecuteUpdateAsync(s => s.SetProperty(c => c.Permissions.Scope, ActorScope.Own), Ct);

        Assert.Equal(1, await Follows().DropUncoveredAsync(chat, Ct));

        Assert.Equal(["WI-own"], Followed(chat));
    }

    // ---- Delivery -----------------------------------------------------------------------------------------------------------

    private sealed class FakeRunner : IChatTurnRunner
    {
        public bool Busy { get; set; }
        public bool FailsAfterStarting { get; set; }
        /// <summary>When set, the turn ends at once, after running this (which may save the event message).</summary>
        public Func<Guid, Guid, Task>? EndsAfter { get; set; }
        public List<(Guid Chat, string Text, Guid Turn)> Turns { get; } = new();

        public Task<Guid?> TrySubmitEventIfIdleAsync(Guid chatSessionId, string eventText, Func<Guid, Task> onStarting, Func<Guid, bool, Task> onEnded)
            => StartAsync(chatSessionId, eventText, onStarting, onEnded);

        private async Task<Guid?> StartAsync(Guid chat, string text, Func<Guid, Task> onStarting, Func<Guid, bool, Task> onEnded)
        {
            if (Busy) return null;
            var turn = Guid.NewGuid();
            await onStarting(turn);
            if (FailsAfterStarting) throw new InvalidOperationException("announce failed");
            Turns.Add((chat, text, turn));
            if (EndsAfter is not null)
            {
                await EndsAfter(chat, turn);
                await onEnded(turn, false);
            }
            return turn;
        }

        public Task<Guid> SubmitAsync(Guid chatSessionId, string userMessage, string? openWorkItemId = null, string? openLoopDocument = null, string? openSettingsSection = null) => throw new NotSupportedException();
        public Task<Guid?> TrySubmitIfIdleAsync(Guid chatSessionId, string userMessage, Func<Guid, Task> onStarting, Func<Guid, bool, Task> onEnded) => throw new NotSupportedException();
        public Task InterruptAsync(Guid chatSessionId) => throw new NotSupportedException();
        public Guid? ActiveTurnId(Guid chatSessionId) => null;
        public bool AnyTurnActive => false;
        public Task DeleteAsync(Guid chatSessionId, Func<Task> delete) => throw new NotSupportedException();
        public Task<bool> TryDeleteIfIdleAsync(Guid chatSessionId, Func<Task<bool>> delete) => throw new NotSupportedException();
    }

    private ChatWakeUpDispatcher Dispatcher(FakeRunner runner)
    {
        var services = new ServiceCollection().AddScoped(_ => _db.Fresh()).BuildServiceProvider();
        return new ChatWakeUpDispatcher(services.GetRequiredService<IServiceScopeFactory>(), runner, new WorkItemChangeFeed(), NullLogger<ChatWakeUpDispatcher>.Instance);
    }

    private async Task QueueAsync(Guid chat, params WorkItemChange[] changes)
    {
        var at = DateTime.UtcNow.AddMinutes(-10);
        foreach (var change in changes)
        {
            _db.Context.ChatWakeUps.Add(new ChatWakeUp
            {
                Id = Guid.NewGuid(), ChatSessionId = chat, WorkItemId = change.WorkItemId, RunId = change.RunId, Kind = change.Kind.ToString(),
                Payload = System.Text.Json.JsonSerializer.Serialize(change), CreatedAt = at = at.AddSeconds(1),
            });
        }
        await _db.Context.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task Wake_ups_go_back_to_pending_when_the_turn_fails_to_start()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        await QueueAsync(chat, Parked("WI-1"));
        var runner = new FakeRunner { FailsAfterStarting = true };

        Assert.Equal(0, await Dispatcher(runner).DeliverPendingAsync(Ct));

        Assert.All(WakeUps(), w => { Assert.Null(w.DeliveredTurnId); Assert.Null(w.DeliveredAt); });
    }

    [Fact]
    public async Task An_idle_chat_gets_every_pending_wake_up_in_one_turn_oldest_first()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        await QueueAsync(chat, Parked("WI-1", node: "First stop"), new("WI-2", Guid.NewGuid(), WorkItemChangeKind.Completed, "Run completed"), Parked("WI-3", node: "Third stop"));
        var runner = new FakeRunner();

        var started = await Dispatcher(runner).DeliverPendingAsync(Ct);

        Assert.Equal(1, started);
        var turn = Assert.Single(runner.Turns);
        Assert.Equal(chat, turn.Chat);
        Assert.True(turn.Text.IndexOf("WI-1", StringComparison.Ordinal) < turn.Text.IndexOf("WI-2", StringComparison.Ordinal));
        Assert.True(turn.Text.IndexOf("WI-2", StringComparison.Ordinal) < turn.Text.IndexOf("WI-3", StringComparison.Ordinal));
        Assert.Contains("First stop", turn.Text);
        Assert.Contains("3 changes", turn.Text);
        Assert.All(WakeUps(), w => Assert.Equal(turn.Turn, w.DeliveredTurnId));
    }

    [Fact]
    public async Task A_busy_chat_keeps_its_wake_ups_and_gets_them_when_it_is_idle()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        await QueueAsync(chat, Parked("WI-1"));
        var runner = new FakeRunner { Busy = true };
        var dispatcher = Dispatcher(runner);

        Assert.Equal(0, await dispatcher.DeliverPendingAsync(Ct));
        Assert.Equal(0, await dispatcher.DeliverPendingAsync(Ct));
        Assert.All(WakeUps(), w => Assert.Null(w.DeliveredTurnId));

        runner.Busy = false;
        await QueueAsync(chat, Parked("WI-2"));
        Assert.Equal(1, await dispatcher.DeliverPendingAsync(Ct));

        var turn = Assert.Single(runner.Turns);
        Assert.Contains("WI-1", turn.Text);
        Assert.Contains("WI-2", turn.Text);
        // Delivered once: a pass after it has nothing left to say.
        Assert.Equal(0, await dispatcher.DeliverPendingAsync(Ct));
    }

    [Fact]
    public async Task Wake_ups_queued_before_a_restart_are_delivered_by_a_new_dispatcher()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        await QueueAsync(chat, Parked("WI-1"));
        // The first process dies before it ever delivers; a fresh one reads the same database.
        Assert.Equal(0, await Dispatcher(new FakeRunner { Busy = true }).DeliverPendingAsync(Ct));
        Assert.Single(WakeUps());
        var restarted = new FakeRunner();

        await Dispatcher(restarted).DeliverPendingAsync(Ct);

        Assert.Contains("WI-1", Assert.Single(restarted.Turns).Text);
    }

    [Fact]
    public async Task A_turn_that_ended_without_saving_its_event_puts_its_wake_ups_back()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        await QueueAsync(chat, Parked("WI-1"));

        await Dispatcher(new FakeRunner { EndsAfter = (_, _) => Task.CompletedTask }).DeliverPendingAsync(Ct);

        Assert.All(WakeUps(), w => Assert.Null(w.DeliveredTurnId));
    }

    [Fact]
    public async Task A_turn_that_saved_its_event_keeps_its_wake_ups_delivered()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        await QueueAsync(chat, Parked("WI-1"));
        var runner = new FakeRunner
        {
            EndsAfter = async (id, turn) =>
            {
                await using var ctx = _db.Fresh();
                ctx.ChatMessages.Add(new ChatMessage { Id = turn, ChatSessionId = id, Role = ChatMessageRole.Event, Content = "x", Sequence = 0, CreatedAt = DateTime.UtcNow });
                await ctx.SaveChangesAsync(Ct);
            },
        };

        await Dispatcher(runner).DeliverPendingAsync(Ct);

        Assert.All(WakeUps(), w => Assert.NotNull(w.DeliveredTurnId));
    }

    [Fact]
    public async Task An_event_another_turn_saved_after_this_one_started_does_not_count_as_this_turns()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        await QueueAsync(chat, Parked("WI-1"));
        var runner = new FakeRunner
        {
            EndsAfter = async (id, _) =>
            {
                await using var ctx = _db.Fresh();
                ctx.ChatMessages.Add(new ChatMessage { Id = Guid.NewGuid(), ChatSessionId = id, Role = ChatMessageRole.Event, Content = "a later turn", Sequence = 0, CreatedAt = DateTime.UtcNow.AddMinutes(1) });
                await ctx.SaveChangesAsync(Ct);
            },
        };

        await Dispatcher(runner).DeliverPendingAsync(Ct);

        Assert.All(WakeUps(), w => { Assert.Null(w.DeliveredTurnId); Assert.Null(w.DeliveredAt); });
    }

    [Fact]
    public async Task A_wake_up_stamped_by_a_process_that_died_before_saving_is_pending_again_at_the_next_start()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        await QueueAsync(chat, Parked("WI-1"));
        await _db.Context.ChatWakeUps.ExecuteUpdateAsync(s => s.SetProperty(w => w.DeliveredTurnId, Guid.NewGuid()).SetProperty(w => w.DeliveredAt, DateTime.UtcNow), Ct);
        var runner = new FakeRunner();
        var dispatcher = Dispatcher(runner);

        await dispatcher.StartAsync(Ct);
        try { await WaitForAsync(() => runner.Turns.Count == 1); }
        finally { await dispatcher.StopAsync(CancellationToken.None); }

        Assert.Contains("WI-1", Assert.Single(runner.Turns).Text);
    }

    [Fact]
    public async Task A_park_reaches_a_chat_that_follows_it_through_the_recorder_and_the_dispatcher_without_anyone_calling_in()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        var feed = new WorkItemChangeFeed();
        var services = new ServiceCollection().AddScoped(_ => _db.Fresh())
            .AddScoped<IChatFollowService>(sp => Follows(sp.GetRequiredService<AppDbContext>())).BuildServiceProvider();
        var recorder = new ChatFollowRecorder(feed, services.GetRequiredService<IServiceScopeFactory>());
        var runner = new FakeRunner();
        var dispatcher = new ChatWakeUpDispatcher(services.GetRequiredService<IServiceScopeFactory>(), runner, feed, NullLogger<ChatWakeUpDispatcher>.Instance);
        await recorder.StartAsync(Ct);
        await dispatcher.StartAsync(Ct);
        try
        {
            await feed.PublishAsync(Parked("WI-1", node: "Sign off", prompt: "Ship it?"));
            await WaitForAsync(() => runner.Turns.Count == 1);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
            await recorder.StopAsync(CancellationToken.None);
        }

        var turn = Assert.Single(runner.Turns);
        Assert.Equal(chat, turn.Chat);
        Assert.Contains("Sign off", turn.Text);
        Assert.Contains("Ship it?", turn.Text);
    }

    private static async Task WaitForAsync(Func<bool> done)
    {
        var until = DateTime.UtcNow + TestLimits.Wait;
        while (!done() && DateTime.UtcNow < until)
            await Task.Delay(50, Ct);
        Assert.True(done(), "timed out waiting");
    }

    [Fact]
    public async Task A_work_item_that_cannot_be_read_still_gets_its_wake_up_queued()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        Item("WI-1");
        await Follows().FollowAsync(chat, "WI-1", Ct);
        var workItems = new Mock<IWorkItemManager>();
        workItems.Setup(w => w.GetWorkItemAsync(It.IsAny<string>())).ThrowsAsync(new HttpRequestException("server down"));
        var service = new ChatFollowService(_db.Context, workItems.Object, Policy(_db.Context), _notifier.Object, NullLogger<ChatFollowService>.Instance);

        await service.RecordAsync(Parked("WI-1"), Ct);

        Assert.Single(WakeUps());
        Assert.Equal(["WI-1"], Followed(chat));
    }

    [Fact]
    public async Task Each_chat_gets_its_own_turn()
    {
        var one = await SeedChatAsync(ActorScope.All);
        var two = await SeedChatAsync(ActorScope.All);
        await QueueAsync(one, Parked("WI-1"));
        await QueueAsync(two, Parked("WI-2"));
        var runner = new FakeRunner();

        Assert.Equal(2, await Dispatcher(runner).DeliverPendingAsync(Ct));

        Assert.Equal(new[] { one, two }.Order(), runner.Turns.Select(t => t.Chat).Order());
    }

    // ---- What the turn says -------------------------------------------------------------------------------------------------

    [Fact]
    public void The_turn_names_the_item_the_run_the_node_its_prompt_and_its_outputs()
    {
        var run = Guid.NewGuid();
        var wake = new ChatWakeUp
        {
            Id = Guid.NewGuid(), ChatSessionId = Guid.NewGuid(), WorkItemId = "WI-9", RunId = run, Kind = "Parked", CreatedAt = DateTime.UtcNow,
            Payload = System.Text.Json.JsonSerializer.Serialize(new WorkItemChange("WI-9", run, WorkItemChangeKind.Parked, "Human input needed",
                "Approve the plan", "Human", "Is the plan right?", ["Approve", "Rework"])),
        };

        var text = ChatWakeUpText.Render([wake]);

        Assert.Contains("WI-9", text);
        Assert.Contains(run.ToString(), text);
        Assert.Contains("Human node \"Approve the plan\"", text);
        Assert.Contains("Is the plan right?", text);
        Assert.Contains("Approve, Rework", text);
    }

    [Fact]
    public void A_stop_at_the_step_limit_says_only_the_operator_can_continue_it()
    {
        var wake = new ChatWakeUp
        {
            Id = Guid.NewGuid(), ChatSessionId = Guid.NewGuid(), WorkItemId = "WI-9", Kind = "Parked", CreatedAt = DateTime.UtcNow,
            Payload = System.Text.Json.JsonSerializer.Serialize(new WorkItemChange("WI-9", null, WorkItemChangeKind.Parked,
                "The AI ran 25 steps without human input (limit 25).", "Build", "AI", HaltReason: nameof(HaltReason.MaxAiTraversals))),
        };

        var text = ChatWakeUpText.Render([wake]);

        Assert.Contains("only the operator can continue it", text);
        Assert.Contains("25 steps", text);
    }

    // ---- The turn runner ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_runner_starts_an_event_turn_only_on_an_idle_chat_and_never_interrupts_a_running_one()
    {
        var chat = new Mock<IChatService>();
        var release = new TaskCompletionSource();
        var executed = new List<string>();
        chat.Setup(c => c.ExecuteEventTurnAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, Guid _, string text, CancellationToken ct) => { executed.Add(text); await release.Task.WaitAsync(ct); });
        var notifier = new Mock<IChatNotifier>();
        notifier.Setup(n => n.TurnStartedAsync(It.IsAny<Guid>(), It.IsAny<Guid>())).Returns(Task.CompletedTask);
        notifier.Setup(n => n.TurnCompletedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<bool>())).Returns(Task.CompletedTask);
        var services = new ServiceCollection().AddScoped(_ => chat.Object).BuildServiceProvider();
        var runner = ActivatorUtilities.CreateInstance<ChatTurnRunner>(services, notifier.Object, NullLogger<ChatTurnRunner>.Instance);
        var id = Guid.NewGuid();
        var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = await runner.TrySubmitEventIfIdleAsync(id, "first", _ => Task.CompletedTask, (_, interrupted) => { ended.TrySetResult(interrupted); return Task.CompletedTask; });
        var second = await runner.TrySubmitEventIfIdleAsync(id, "second", _ => Task.CompletedTask, (_, _) => Task.CompletedTask);

        Assert.NotNull(first);
        Assert.Null(second);
        release.SetResult();
        Assert.False(await ended.Task.WaitAsync(TestLimits.Wait, Ct));
        Assert.Equal(["first"], executed);
        chat.Verify(c => c.ExecuteTurnAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
