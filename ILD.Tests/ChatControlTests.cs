using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.Entities;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Enums;
using ILD.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ILD.Tests;

/// <summary>
/// A chat's permissions, scope and selected list (ADR-0050): starting with them, changing them
/// and the list and the Repositories permission mid-chat, the transcript lines each change leaves, and the
/// one policy that answers whether a chat may do a thing.
/// </summary>
public sealed class ChatControlTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly Mock<IChatNotifier> _notifier = new();
    private readonly string _scratchRoot = Path.Combine(Path.GetTempPath(), "ild-chat-control-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _db.Dispose();
        try { if (Directory.Exists(_scratchRoot)) Directory.Delete(_scratchRoot, true); } catch { }
    }

    private static readonly HashSet<string> ExistingItems = ["WI-1", "WI-2", "WI-3"];

    private ChatService NewService(AppDbContext? context = null, IAgentAdapter? adapter = null, Exception? readFails = null)
    {
        var workItems = new Mock<IWorkItemManager>();
        workItems.Setup(w => w.GetWorkItemAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => readFails is null ? (ExistingItems.Contains(id) ? new WorkItemView { Id = id, Title = $"Title {id}", Permissions = new ILD.Core.Services.Remote.RemoteWorkItemPermissions { OpenPr = ILD.Core.Services.Remote.RemoteWorkItemPermissionState.Allow, Merge = ILD.Core.Services.Remote.RemoteWorkItemPermissionState.Ask, PrComments = ILD.Core.Services.Remote.RemoteWorkItemPermissionState.Allow, IssueComments = ILD.Core.Services.Remote.RemoteWorkItemPermissionState.Allow, CreateWorkItems = ILD.Core.Services.Remote.RemoteWorkItemPermissionState.Ask } } : null) : throw readFails);
        var registry = Mock.Of<IAgentAdapterRegistry>(r =>
            r.ResolveForProvider(It.IsAny<AiProvider>()) == (Func<IAgentAdapter>)(() => adapter!)).WithDeclaredTraits();
        return new ChatService(context ?? _db.Context, _db.Providers, registry, _notifier.Object,
            new ChatOptions { ScratchRoot = _scratchRoot }, _db.LoopRuns, new ChatLoopScratchpad(), new ChatCloneCoordinator(),
            claudeProjects: TestClaudeProjectFolders.Instance, runHost: LocalRunHost.Shared, workItems: workItems.Object);
    }

    private async Task<AiProvider> SeedProviderAsync()
    {
        var provider = new AiProvider
        {
            Id = Guid.NewGuid(), Name = "p1", Type = "claude-code", BaseUrl = "http://localhost", Model = "m",
            Parallelism = 1, CreatedAt = DateTime.UtcNow,
        };
        _db.Context.AiAgents.Add(provider.Agent());
        await _db.Context.SaveChangesAsync();
        return provider;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;


    private async Task<Guid> StartAsync(ActorPermissions? permissions = null, string[]? list = null, bool overrideItemPermissions = false)
    {
        var provider = await SeedProviderAsync();
        return (await NewService().StartAsync("alice", provider.Id, false, permissions ?? ActorPermissions.ForNewChat(), list, overrideItemPermissions, Ct)).Id;
    }

    private static ActorPermissions With(Action<ActorPermissions> change)
    {
        var permissions = ActorPermissions.ForNewChat();
        change(permissions);
        return permissions;
    }

    private ChatSession Stored(Guid id)
    {
        using var ctx = _db.Fresh();
        return ctx.ChatSessions.AsNoTracking().Single(c => c.Id == id);
    }

    private List<string> StoredList(Guid id)
    {
        using var ctx = _db.Fresh();
        return ctx.ActorSelectedWorkItems.Where(i => i.ChatSessionId == id).Select(i => i.WorkItemId).OrderBy(i => i).ToList();
    }

    [Fact]
    public async Task A_chat_started_without_permissions_gets_the_new_chat_defaults()
    {
        var provider = await SeedProviderAsync();

        var view = await NewService().StartAsync("alice", provider.Id, false, Ct);

        Assert.True(Stored(view.Id).Permissions.SameAs(ActorPermissions.ForNewChat()));
        Assert.True(view.Permissions!.SameAs(ActorPermissions.ForNewChat()));
    }

    [Theory]
    [InlineData(ActorScope.Own)]
    [InlineData(ActorScope.Selected)]
    [InlineData(ActorScope.All)]
    public async Task A_chat_can_be_started_with_any_scope(ActorScope scope)
    {
        var id = await StartAsync(With(p => p.Scope = scope));

        Assert.Equal(scope, Stored(id).Permissions.Scope);
        Assert.Equal(scope, (await NewService().GetByIdAsync("alice", id, Ct))!.Permissions!.Scope);
    }

    [Fact]
    public async Task The_list_given_at_start_is_trimmed_and_without_repeats()
    {
        var id = await StartAsync(With(p => p.Scope = ActorScope.Selected), [" WI-2 ", "WI-1", "WI-2", ""]);

        Assert.Equal(["WI-1", "WI-2"], StoredList(id));
    }

    [Fact]
    public async Task Starting_with_a_work_item_that_does_not_exist_is_refused()
    {
        var provider = await SeedProviderAsync();
        var svc = NewService();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.StartAsync("alice", provider.Id, false, With(p => p.Scope = ActorScope.Selected), ["WI-404"], false, Ct));
        Assert.Empty(_db.Context.ChatSessions);
    }

    [Fact]
    public async Task Changing_a_permission_is_stored_recorded_and_announced()
    {
        var id = await StartAsync();

        Assert.True(await NewService().UpdateSettingsAsync("alice", id,
            new ChatSettingsUpdate(new ActorPermissionsPatch(ManageRuns: ActorPermissionState.Allow)), Ct));

        Assert.Equal(ActorPermissionState.Allow, Stored(id).Permissions.ManageRuns);
        using var ctx = _db.Fresh();
        var change = Assert.Single(ctx.ChatSettingChanges.Where(c => c.ChatSessionId == id));
        Assert.Equal(("Manage runs", "ask", "allow"), (change.Setting, change.OldValue, change.NewValue));
        _notifier.Verify(n => n.SettingsChangedAsync("alice", id), Times.Once);
        var view = await NewService().GetByIdAsync("alice", id, Ct);
        Assert.Equal("Manage runs", Assert.Single(view!.SettingChanges!).Setting);
    }

    [Fact]
    public async Task Two_changes_to_different_permissions_made_together_both_land()
    {
        var id = await StartAsync();
        for (var round = 0; round < 25; round++)
        {
            var control = round % 2 == 0 ? ActorPermissionState.Allow : ActorPermissionState.Off;
            var answer = round % 2 == 0 ? ActorPermissionState.Off : ActorPermissionState.Allow;
            await using var first = _db.OnOwnConnection();
            await using var second = _db.OnOwnConnection();

            await Task.WhenAll(
                Task.Run(() => NewService(first).UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(new ActorPermissionsPatch(ManageRuns: control)), Ct), Ct),
                Task.Run(() => NewService(second).UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(new ActorPermissionsPatch(EditWorkItems: answer)), Ct), Ct));

            var stored = Stored(id).Permissions;
            Assert.Equal((control, answer), (stored.ManageRuns, stored.EditWorkItems));
        }
    }

    [Fact]
    public async Task Changing_the_scope_is_recorded()
    {
        var id = await StartAsync();

        await NewService().UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(new ActorPermissionsPatch(Scope: ActorScope.All)), Ct);

        Assert.Equal(ActorScope.All, Stored(id).Permissions.Scope);
        using var ctx = _db.Fresh();
        var change = Assert.Single(ctx.ChatSettingChanges);
        Assert.Equal(("Scope", "own", "all"), (change.Setting, change.OldValue, change.NewValue));
    }

    [Fact]
    public async Task Saying_what_it_already_is_changes_and_records_nothing()
    {
        var id = await StartAsync(With(p => p.Scope = ActorScope.Selected), ["WI-1"]);

        await NewService().UpdateSettingsAsync("alice", id,
            new ChatSettingsUpdate(new ActorPermissionsPatch(ManageRuns: ActorPermissionState.Ask, Scope: ActorScope.Selected), null, ["WI-1"], ["WI-3"]), Ct);

        using var ctx = _db.Fresh();
        Assert.Empty(ctx.ChatSettingChanges);
        _notifier.Verify(n => n.SettingsChangedAsync(It.IsAny<string>(), It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Items_are_added_to_and_removed_from_the_list_and_the_change_records_the_whole_list()
    {
        var id = await StartAsync(With(p => p.Scope = ActorScope.Selected), ["WI-1"]);
        var svc = NewService();

        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(AddWorkItemIds: ["WI-2", "WI-1"]), Ct);
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(RemoveWorkItemIds: ["WI-1"]), Ct);

        Assert.Equal(["WI-2"], StoredList(id));
        using var ctx = _db.Fresh();
        var changes = ctx.ChatSettingChanges.Where(c => c.ChatSessionId == id).AsEnumerable().OrderBy(c => c.At).ToList();
        Assert.Equal(2, changes.Count);
        Assert.Equal(("WI-1", "WI-1, WI-2"), (changes[0].OldValue, changes[0].NewValue));
        Assert.Equal(("WI-1, WI-2", "WI-2"), (changes[1].OldValue, changes[1].NewValue));
    }

    [Fact]
    public async Task An_item_that_no_longer_exists_stays_on_the_list_shown_as_gone_and_can_be_removed()
    {
        var id = await StartAsync(With(p => p.Scope = ActorScope.Selected), ["WI-1"]);
        _db.Context.ActorSelectedWorkItems.Add(new ActorSelectedWorkItem
        {
            Id = Guid.NewGuid(), ChatSessionId = id, WorkItemId = "WI-404", AddedAt = DateTime.UtcNow.AddMinutes(1),
        });
        await _db.Context.SaveChangesAsync(Ct);
        var svc = NewService();

        var items = (await svc.GetByIdAsync("alice", id, Ct))!.SelectedItems!;
        Assert.Equal(("WI-1", "Title WI-1", false), (items[0].WorkItemId, items[0].Title, items[0].Gone));
        Assert.Equal(("WI-404", null, true), (items[1].WorkItemId, items[1].Title, items[1].Gone));

        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(RemoveWorkItemIds: ["WI-404"]), Ct);
        Assert.Equal(["WI-1"], StoredList(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_chat_opens_with_its_list_when_the_work_item_server_is_down_or_too_slow(bool timesOut)
    {
        var id = await StartAsync(With(p => p.Scope = ActorScope.Selected), ["WI-1"]);
        Exception failure = timesOut ? new TaskCanceledException("timed out") : new HttpRequestException("down");

        var item = Assert.Single((await NewService(readFails: failure).GetByIdAsync("alice", id, Ct))!.SelectedItems!);

        Assert.Equal(("WI-1", null, false), (item.WorkItemId, item.Title, item.Gone));
    }

    [Fact]
    public async Task Adding_a_work_item_that_does_not_exist_is_refused()
    {
        var id = await StartAsync(With(p => p.Scope = ActorScope.Selected));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NewService().UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(AddWorkItemIds: ["WI-404"]), Ct));
        Assert.Empty(StoredList(id));
    }

    /// <summary>Stores the chat's tool list as an older chat may hold it.</summary>
    private async Task SetToolsAsync(Guid id, string csv)
    {
        using var ctx = _db.Fresh();
        await ctx.ChatSessions.Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.ToolAllowlistCsv, csv), Ct);
    }

    [Fact]
    public async Task Changing_Repositories_touches_only_that_key_and_is_recorded_once()
    {
        var id = await StartAsync();
        await SetToolsAsync(id, "read,ild");

        await NewService().UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(Repositories: true), Ct);

        Assert.Equal("read,ild,repositories", Stored(id).ToolAllowlistCsv);
        using (var ctx = _db.Fresh())
        {
            var change = Assert.Single(ctx.ChatSettingChanges);
            Assert.Equal(("Repositories", "Off", "Allow"), (change.Setting, change.OldValue, change.NewValue));
        }

        await NewService().UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(Repositories: false), Ct);

        Assert.Equal("read,ild", Stored(id).ToolAllowlistCsv);
        using var after = _db.Fresh();
        Assert.Equal(new[] { "Repositories", "Repositories" }, after.ChatSettingChanges.Select(c => c.Setting).ToArray());
    }

    [Fact]
    public async Task Saying_what_Repositories_already_is_changes_and_records_nothing()
    {
        var id = await StartAsync();

        await NewService().UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(Repositories: false), Ct);

        Assert.Equal("read,write,execute,ild", Stored(id).ToolAllowlistCsv);
        using var ctx = _db.Fresh();
        Assert.Empty(ctx.ChatSettingChanges);
    }

    [Fact]
    public async Task A_chat_without_ild_cannot_turn_Repositories_on()
    {
        var id = await StartAsync();
        await SetToolsAsync(id, "read");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NewService().UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(Repositories: true), Ct));

        Assert.Equal("read", Stored(id).ToolAllowlistCsv);
        using var ctx = _db.Fresh();
        Assert.Empty(ctx.ChatSettingChanges);
    }

    [Fact]
    public async Task Another_users_chat_or_an_unknown_one_is_not_found()
    {
        var id = await StartAsync();
        var svc = NewService();
        var update = new ChatSettingsUpdate(new ActorPermissionsPatch(Scope: ActorScope.All));

        Assert.False(await svc.UpdateSettingsAsync("bob", id, update, Ct));
        Assert.False(await svc.UpdateSettingsAsync("alice", Guid.NewGuid(), update, Ct));
        Assert.Equal(ActorScope.Own, Stored(id).Permissions.Scope);
    }

    [Fact]
    public async Task A_change_made_while_a_turn_holds_the_chat_survives_that_turns_save()
    {
        var id = await StartAsync();
        // The turn's own tracked copy of the chat, loaded before the operator changes anything.
        var turnCopy = await _db.Context.ChatSessions.FirstAsync(c => c.Id == id, Ct);
        using var requestContext = _db.Fresh();

        await NewService(requestContext).UpdateSettingsAsync("alice", id,
            new ChatSettingsUpdate(new ActorPermissionsPatch(ManageRuns: ActorPermissionState.Allow, Scope: ActorScope.All), true), Ct);
        turnCopy.UpdatedAt = DateTime.UtcNow;
        await _db.Context.SaveChangesAsync(Ct);

        var stored = Stored(id);
        Assert.Equal(ActorPermissionState.Allow, stored.Permissions.ManageRuns);
        Assert.Equal(ActorScope.All, stored.Permissions.Scope);
        Assert.Equal("read,write,execute,ild,repositories", stored.ToolAllowlistCsv);
    }

    [Fact]
    public async Task Deleting_the_chat_removes_its_list_and_its_setting_lines()
    {
        var id = await StartAsync(With(p => p.Scope = ActorScope.Selected), ["WI-1"]);
        var svc = NewService();
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(new ActorPermissionsPatch(Scope: ActorScope.All)), Ct);

        Assert.True(await svc.DeleteAsync("alice", id, Ct));

        using var ctx = _db.Fresh();
        Assert.Empty(ctx.ActorSelectedWorkItems);
        Assert.Empty(ctx.ChatSettingChanges);
    }

    [Fact]
    public async Task The_history_row_carries_the_permissions()
    {
        await StartAsync(With(p => p.Scope = ActorScope.All));

        var row = Assert.Single(await NewService().ListForUserAsync("alice", Ct));

        Assert.Equal(ActorScope.All, row.Permissions!.Scope);
    }

    [Fact]
    public async Task The_operator_reads_a_chats_permissions_with_its_selected_list()
    {
        var id = await StartAsync(With(p => p.Scope = ActorScope.Selected), ["WI-2", "WI-1"]);

        var view = await NewService().GetPermissionsAsync("alice", id, Ct);

        Assert.Equal(ActorScope.Selected, view!.Permissions.Scope);
        Assert.Equal(["WI-1", "WI-2"], view.SelectedWorkItemIds.OrderBy(i => i));
        Assert.Null(await NewService().GetPermissionsAsync("bob", id, Ct));
    }

    // ── telling the agent its permissions ────────────────────────────────────

    [Fact]
    public async Task Each_turn_opens_with_the_permissions_as_they_are_then_and_a_change_shows_on_the_next_turn()
    {
        var id = await StartAsync(With(p => { p.CreateWorkItems = ActorPermissionState.Off; p.ManageRuns = ActorPermissionState.Ask; }));
        var adapter = new RecordingChatAdapter();

        await NewService(_db.Fresh(), adapter).ExecuteTurnAsync(id, Guid.NewGuid(), "first", CancellationToken.None);
        await NewService(_db.Fresh()).UpdateSettingsAsync("alice", id,
            new ChatSettingsUpdate(new ActorPermissionsPatch(CreateWorkItems: ActorPermissionState.Allow)), Ct);
        await NewService(_db.Fresh(), adapter).ExecuteTurnAsync(id, Guid.NewGuid(), "second", CancellationToken.None);

        Assert.StartsWith("Your permissions", adapter.Prompts[0]);
        Assert.Contains("- Creating new work items: off", adapter.Prompts[0]);
        Assert.Contains("preview): ask", adapter.Prompts[0]);
        Assert.Contains("- Changing variables and loop templates: always a request", adapter.Prompts[0]);
        Assert.Contains("- Scope: the work items you created", adapter.Prompts[0]);
        Assert.EndsWith("first", adapter.Prompts[0]);
        Assert.StartsWith("Your permissions", adapter.Prompts[1]);
        Assert.Contains("- Creating new work items: allow", adapter.Prompts[1]);
        Assert.DoesNotContain("Creating new work items: off", adapter.Prompts[1]);
        Assert.DoesNotContain("not allowed this chat to create work items", adapter.Prompts[0]);
    }

    [Fact]
    public async Task The_block_names_the_permissions_of_the_open_work_item_when_there_is_one_and_only_then()
    {
        var id = await StartAsync(With(p => p.EditWorkItems = ActorPermissionState.Allow));
        var adapter = new RecordingChatAdapter();

        await NewService(_db.Fresh(), adapter).ExecuteTurnAsync(id, Guid.NewGuid(), "closed", openWorkItemId: null, openLoopDocument: null, CancellationToken.None);
        await NewService(_db.Fresh(), adapter).ExecuteTurnAsync(id, Guid.NewGuid(), "open", "WI-1", openLoopDocument: null, CancellationToken.None);

        Assert.DoesNotContain("Open work item", adapter.Prompts[0]);
        Assert.StartsWith("Your permissions", adapter.Prompts[1]);
        Assert.Contains("- Open work item WI-1's own: open PR allow, merge ask, PR comments allow, issue comments allow, create follow-up items ask.", adapter.Prompts[1]);
        Assert.Contains("[Chat Context]", adapter.Prompts[1]);
        Assert.EndsWith("open", adapter.Prompts[1]);
    }

    // ── the policy ───────────────────────────────────────────────────────────

    private static AgentCaller ChatCaller(Guid id) => new(true, false, "chat", id, null);

    private ActorPolicy Policy(AppDbContext? context = null)
    {
        var workItems = Mock.Of<IWorkItemManager>();
        var ctx = context ?? _db.Context;
        return new ActorPolicy(ctx, new AgentSessionResolver(ctx, _db.LoopRuns, workItems, TestActors.Instance), workItems);
    }

    public static TheoryData<ActorAction, ActorPermissionState, ActorDecisionKind> NonItemActions()
    {
        var data = new TheoryData<ActorAction, ActorPermissionState, ActorDecisionKind>();
        foreach (var action in new[] { ActorAction.CreateWorkItem, ActorAction.Edit, ActorAction.ControlRuns, ActorAction.AnswerRun })
        {
            data.Add(action, ActorPermissionState.Off, ActorDecisionKind.Refuse);
            data.Add(action, ActorPermissionState.Ask, ActorDecisionKind.Request);
            data.Add(action, ActorPermissionState.Allow, ActorDecisionKind.Act);
        }
        return data;
    }

    private static void Set(ActorPermissions permissions, ActorAction action, ActorPermissionState state)
    {
        switch (action)
        {
            case ActorAction.CreateWorkItem: permissions.CreateWorkItems = state; break;
            case ActorAction.Edit: permissions.EditWorkItems = state; break;
            default: permissions.ManageRuns = state; break;
        }
    }

    [Theory]
    [MemberData(nameof(NonItemActions))]
    public async Task A_chat_refuses_asks_or_acts_by_the_state_of_each_permission(ActorAction action, ActorPermissionState state, ActorDecisionKind expected)
    {
        var id = await StartAsync(With(p => Set(p, action, state)));

        var decision = await Policy().DecideAsync(ChatCaller(id), action, new WorkItemView { Id = "WI-2", CreatedByChatSessionId = id });

        Assert.Equal(expected, decision.Kind);
    }

    [Theory]
    [InlineData(ActorPermissionState.Off, ActorDecisionKind.Refuse)]
    [InlineData(ActorPermissionState.Ask, ActorDecisionKind.Request)]
    [InlineData(ActorPermissionState.Allow, ActorDecisionKind.Act)]
    public async Task Edit_work_items_decides_an_edit_of_a_work_item_the_chat_made_with_no_exception_for_its_own(ActorPermissionState state, ActorDecisionKind expected)
    {
        var id = await StartAsync(With(p => p.EditWorkItems = state));

        var decision = await Policy().DecideAsync(ChatCaller(id), ActorAction.Edit, new WorkItemView { Id = "WI-2", CreatedByChatSessionId = id });

        Assert.Equal(expected, decision.Kind);
    }

    [Theory]
    [InlineData("own", ActorScope.Own, ActorDecisionKind.Act)]
    [InlineData("listed", ActorScope.Own, ActorDecisionKind.Request)]
    [InlineData("other", ActorScope.Own, ActorDecisionKind.Request)]
    [InlineData("own", ActorScope.Selected, ActorDecisionKind.Act)]
    [InlineData("listed", ActorScope.Selected, ActorDecisionKind.Act)]
    [InlineData("other", ActorScope.Selected, ActorDecisionKind.Request)]
    [InlineData("another-chats", ActorScope.Selected, ActorDecisionKind.Request)]
    [InlineData("a-runs", ActorScope.Selected, ActorDecisionKind.Request)]
    [InlineData("own", ActorScope.All, ActorDecisionKind.Act)]
    [InlineData("listed", ActorScope.All, ActorDecisionKind.Act)]
    [InlineData("other", ActorScope.All, ActorDecisionKind.Act)]
    public async Task Inside_the_scope_the_items_permission_applies_and_outside_it_the_act_becomes_a_request(string kind, ActorScope scope, ActorDecisionKind expected)
    {
        var id = await StartAsync(With(p => p.Scope = scope), ["WI-1"]);
        var item = kind switch
        {
            "own" => new WorkItemView { Id = "WI-2", CreatedByChatSessionId = id },
            "listed" => new WorkItemView { Id = "WI-1", Permissions = Allowing() },
            "another-chats" => new WorkItemView { Id = "WI-2", CreatedByChatSessionId = Guid.NewGuid(), Permissions = Allowing() },
            "a-runs" => new WorkItemView { Id = "WI-2", CreatedByLoopRunId = Guid.NewGuid(), Permissions = Allowing() },
            _ => new WorkItemView { Id = "WI-3", Permissions = Allowing() },
        };

        Assert.Equal(expected, (await Policy().DecideAsync(ChatCaller(id), ActorAction.Edit, item)).Kind);
    }

    private static RemoteWorkItemPermissions Allowing() => new()
    {
        OpenPr = RemoteWorkItemPermissionState.Allow, CreateWorkItems = RemoteWorkItemPermissionState.Allow, Merge = RemoteWorkItemPermissionState.Allow,
        PrComments = RemoteWorkItemPermissionState.Allow, IssueComments = RemoteWorkItemPermissionState.Allow,
    };

    [Fact]
    public async Task Inside_the_scope_a_merge_the_item_asks_for_makes_the_chat_ask()
    {
        var id = await StartAsync(With(p => { p.Scope = ActorScope.All; p.ManageRuns = ActorPermissionState.Allow; }));
        var item = new WorkItemView { Id = "WI-2", Permissions = new RemoteWorkItemPermissions { Merge = RemoteWorkItemPermissionState.Ask } };

        Assert.Equal(ActorDecisionKind.Request, (await Policy().DecideAsync(ChatCaller(id), ActorAction.Merge, item)).Kind);
    }

    // ── the override of work item permissions (ADR-0052) ─────────────────────

    private static WorkItemView AskingItem(Guid? createdBy = null) => new()
    {
        Id = "WI-2", CreatedByChatSessionId = createdBy,
        Permissions = new RemoteWorkItemPermissions
        {
            OpenPr = RemoteWorkItemPermissionState.Ask, Merge = RemoteWorkItemPermissionState.Ask, PrComments = RemoteWorkItemPermissionState.Ask, IssueComments = RemoteWorkItemPermissionState.Ask,
        },
    };

    private Task SetOverrideAsync(Guid id, bool value)
        => NewService(_db.Fresh()).UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(OverrideWorkItemPermissions: value), Ct);

    [Theory]
    [InlineData(ActorAction.Merge)]
    [InlineData(ActorAction.OpenPr)]
    [InlineData(ActorAction.PrComment)]
    [InlineData(ActorAction.IssueComment)]
    public async Task With_the_override_off_an_item_that_asks_makes_the_chat_ask(ActorAction action)
    {
        var id = await StartAsync(With(p => { p.Scope = ActorScope.All; p.ManageRuns = ActorPermissionState.Allow; }));

        Assert.False(Stored(id).OverrideWorkItemPermissions);
        Assert.Equal(ActorDecisionKind.Request, (await Policy().DecideAsync(ChatCaller(id), action, AskingItem())).Kind);
    }

    [Theory]
    [InlineData(ActorAction.Merge)]
    [InlineData(ActorAction.OpenPr)]
    [InlineData(ActorAction.PrComment)]
    [InlineData(ActorAction.IssueComment)]
    public async Task With_the_override_on_an_item_that_asks_is_acted_on_inside_the_scope_as_the_chat(ActorAction action)
    {
        var id = await StartAsync(With(p => { p.Scope = ActorScope.All; p.ManageRuns = ActorPermissionState.Allow; }));
        await SetOverrideAsync(id, true);

        var decision = await Policy().DecideAsync(ChatCaller(id), action, AskingItem());

        Assert.Equal(ActorDecisionKind.Act, decision.Kind);
        if (action == ActorAction.Merge)
            Assert.Equal(RemoteWorkItemActorKind.Chat, decision.Actor!.Kind);
    }

    [Fact]
    public async Task The_override_never_beats_ask_off_or_the_scope()
    {
        var asking = await StartAsync(With(p => { p.Scope = ActorScope.All; p.ManageRuns = ActorPermissionState.Ask; }));
        var off = await StartAsync(With(p => { p.Scope = ActorScope.All; p.ManageRuns = ActorPermissionState.Off; }));
        var outside = await StartAsync(With(p => { p.Scope = ActorScope.Own; p.ManageRuns = ActorPermissionState.Allow; }));
        foreach (var id in new[] { asking, off, outside })
            await SetOverrideAsync(id, true);

        foreach (var action in new[] { ActorAction.Merge, ActorAction.OpenPr, ActorAction.PrComment, ActorAction.IssueComment })
        {
            Assert.Equal(ActorDecisionKind.Request, (await Policy().DecideAsync(ChatCaller(asking), action, AskingItem())).Kind);
            Assert.Equal(ActorDecisionKind.Refuse, (await Policy().DecideAsync(ChatCaller(off), action, AskingItem())).Kind);
            Assert.Equal(ActorDecisionKind.Request, (await Policy().DecideAsync(ChatCaller(outside), action, AskingItem())).Kind);
        }
    }

    [Fact]
    public async Task Turning_the_override_on_or_off_applies_to_the_very_next_call_and_is_written_into_the_chat()
    {
        var id = await StartAsync(With(p => { p.Scope = ActorScope.All; p.ManageRuns = ActorPermissionState.Allow; }));
        var policy = Policy();

        Assert.Equal(ActorDecisionKind.Request, (await policy.DecideAsync(ChatCaller(id), ActorAction.Merge, AskingItem())).Kind);
        await SetOverrideAsync(id, true);
        Assert.Equal(ActorDecisionKind.Act, (await policy.DecideAsync(ChatCaller(id), ActorAction.Merge, AskingItem())).Kind);
        await SetOverrideAsync(id, true);
        await SetOverrideAsync(id, false);
        Assert.Equal(ActorDecisionKind.Request, (await policy.DecideAsync(ChatCaller(id), ActorAction.Merge, AskingItem())).Kind);

        using var ctx = _db.Fresh();
        var changes = ctx.ChatSettingChanges.Where(c => c.ChatSessionId == id).AsEnumerable().OrderBy(c => c.At).ToList();
        Assert.Equal([("Override work item permissions", "Off", "Allow"), ("Override work item permissions", "Allow", "Off")],
            changes.Select(c => (c.Setting, c.OldValue, c.NewValue)));
    }

    [Fact]
    public async Task A_chat_started_with_the_override_has_it_on_before_its_first_message()
    {
        var id = await StartAsync(overrideItemPermissions: true);

        Assert.True((await NewService().GetPermissionsAsync("alice", id, Ct))!.OverrideWorkItemPermissions);
        using var ctx = _db.Fresh();
        Assert.Empty(ctx.ChatSettingChanges.Where(c => c.ChatSessionId == id));
        Assert.Empty(ctx.ChatMessages.Where(m => m.ChatSessionId == id));
    }

    [Fact]
    public async Task A_chat_started_without_the_override_has_it_off()
    {
        var id = await StartAsync();

        Assert.False((await NewService().GetPermissionsAsync("alice", id, Ct))!.OverrideWorkItemPermissions);
    }

    [Fact]
    public async Task The_operator_reads_the_override_with_the_chats_permissions()
    {
        var id = await StartAsync();
        Assert.False((await NewService().GetPermissionsAsync("alice", id, Ct))!.OverrideWorkItemPermissions);

        await SetOverrideAsync(id, true);

        Assert.True((await NewService().GetPermissionsAsync("alice", id, Ct))!.OverrideWorkItemPermissions);
        Assert.True((await NewService().GetByIdAsync("alice", id, Ct))!.OverrideWorkItemPermissions);
    }

    [Fact]
    public void The_agents_permission_text_says_when_the_override_is_on_and_only_then()
    {
        var permissions = ActorPermissions.ForNewChat();

        Assert.DoesNotContain("Override of work item permissions", PermissionsPrompt.ForActor(permissions));
        var on = PermissionsPrompt.ForActor(permissions, overrideItemPermissions: true);
        Assert.Contains("Override of work item permissions: ON", on);
        Assert.Contains("Off and scope still apply", on);
    }

    [Fact]
    public async Task A_change_between_two_checks_takes_effect_at_the_second()
    {
        var id = await StartAsync(With(p => p.Scope = ActorScope.Selected), ["WI-1"]);
        var policy = Policy();
        var item = new WorkItemView { Id = "WI-1", Permissions = Allowing() };
        var svc = NewService(_db.Fresh());

        Assert.Equal(ActorDecisionKind.Act, (await policy.DecideAsync(ChatCaller(id), ActorAction.Edit, item)).Kind);
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(RemoveWorkItemIds: ["WI-1"]), Ct);
        Assert.Equal(ActorDecisionKind.Request, (await policy.DecideAsync(ChatCaller(id), ActorAction.Edit, item)).Kind);
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(new ActorPermissionsPatch(Scope: ActorScope.All)), Ct);
        Assert.Equal(ActorDecisionKind.Act, (await policy.DecideAsync(ChatCaller(id), ActorAction.Edit, item)).Kind);
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(new ActorPermissionsPatch(EditWorkItems: ActorPermissionState.Off)), Ct);
        Assert.Equal(ActorDecisionKind.Refuse, (await policy.DecideAsync(ChatCaller(id), ActorAction.Edit, item)).Kind);
    }

    [Fact]
    public async Task A_chat_with_every_permission_off_neither_acts_nor_asks()
    {
        var id = await StartAsync(ActorPermissions.AllOff());
        var item = new WorkItemView { Id = "WI-1", CreatedByChatSessionId = id };

        foreach (var action in Enum.GetValues<ActorAction>())
            Assert.Equal(ActorDecisionKind.Refuse, (await Policy().DecideAsync(ChatCaller(id), action, item)).Kind);
    }

    [Fact]
    public async Task Only_a_chat_or_a_grant_that_exists_is_an_actor()
    {
        var policy = Policy();
        var item = new WorkItemView { Id = "WI-1" };

        Assert.Equal(ActorDecisionKind.Refuse, (await policy.DecideAsync(ChatCaller(Guid.NewGuid()), ActorAction.Edit, item)).Kind);
        Assert.Equal(ActorDecisionKind.NotAnActor, (await policy.DecideAsync(new AgentCaller(true, false, "run", Guid.NewGuid(), null), ActorAction.Edit, item)).Kind);
        Assert.Equal(ActorDecisionKind.NotAnActor, (await policy.DecideAsync(new AgentCaller(false, false, null, null, "alice"), ActorAction.Edit, item)).Kind);
    }
}
