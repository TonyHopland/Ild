using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ILD.Tests;

/// <summary>
/// A chat's control level and controlled list (ADR-0042): starting at a level, changing it
/// and the list and the tool groups mid-chat, the transcript lines each change leaves, and the
/// one policy that answers whether a chat may control a work item.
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
        workItems.Setup(w => w.QueryEditProposalsAsync(It.IsAny<ILD.Core.Services.Remote.RemoteEditProposalQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        workItems.Setup(w => w.GetWorkItemAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => readFails is null ? (ExistingItems.Contains(id) ? new WorkItemView { Id = id, Title = $"Title {id}" } : null) : throw readFails);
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
        _db.Context.AiProviders.Add(provider);
        await _db.Context.SaveChangesAsync();
        return provider;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> StartAsync(
        ChatControlLevel level = ChatControlLevel.CreateAndPropose, string[]? list = null, string[]? tools = null, bool allowCreate = true)
    {
        var provider = await SeedProviderAsync();
        return (await NewService().StartAsync("alice", provider.Id, tools ?? ["read", "ild"], level, list, allowCreate, Ct)).Id;
    }

    private ChatSession Stored(Guid id)
    {
        using var ctx = _db.Fresh();
        return ctx.ChatSessions.AsNoTracking().Single(c => c.Id == id);
    }

    private List<string> StoredList(Guid id)
    {
        using var ctx = _db.Fresh();
        return ctx.ChatControlledWorkItems.Where(i => i.ChatSessionId == id).Select(i => i.WorkItemId).OrderBy(i => i).ToList();
    }

    [Theory]
    [InlineData(ChatControlLevel.CreateAndPropose)]
    [InlineData(ChatControlLevel.OwnAndSelected)]
    [InlineData(ChatControlLevel.All)]
    public async Task A_chat_can_be_started_at_any_level(ChatControlLevel level)
    {
        var id = await StartAsync(level);

        Assert.Equal(level, Stored(id).ControlLevel);
        var view = await NewService().GetByIdAsync("alice", id, Ct);
        Assert.Equal(level, view!.ControlLevel);
    }

    [Fact]
    public async Task A_chat_started_without_a_level_is_at_level_one()
    {
        var provider = await SeedProviderAsync();

        var view = await NewService().StartAsync("alice", provider.Id, ["read"], Ct);

        Assert.Equal(ChatControlLevel.CreateAndPropose, Stored(view.Id).ControlLevel);
    }

    [Fact]
    public async Task The_list_given_at_start_is_trimmed_and_without_repeats()
    {
        var id = await StartAsync(ChatControlLevel.OwnAndSelected, [" WI-2 ", "WI-1", "WI-2", ""]);

        Assert.Equal(["WI-1", "WI-2"], StoredList(id));
    }

    [Fact]
    public async Task Starting_with_a_work_item_that_does_not_exist_or_an_unknown_level_is_refused()
    {
        var provider = await SeedProviderAsync();
        var svc = NewService();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.StartAsync("alice", provider.Id, null, ChatControlLevel.OwnAndSelected, ["WI-404"], allowCreateWorkItems: true, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.StartAsync("alice", provider.Id, null, (ChatControlLevel)9, null, allowCreateWorkItems: true, Ct));
        Assert.Empty(_db.Context.ChatSessions);
    }

    [Fact]
    public async Task Changing_the_level_is_stored_recorded_and_announced()
    {
        var id = await StartAsync();

        Assert.True(await NewService().UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(Level: ChatControlLevel.All), Ct));

        Assert.Equal(ChatControlLevel.All, Stored(id).ControlLevel);
        using var ctx = _db.Fresh();
        var change = Assert.Single(ctx.ChatSettingChanges.Where(c => c.ChatSessionId == id));
        Assert.Equal("Control level", change.Setting);
        Assert.Equal("Create and propose", change.OldValue);
        Assert.Equal("All", change.NewValue);
        _notifier.Verify(n => n.SettingsChangedAsync("alice", id), Times.Once);
        var view = await NewService().GetByIdAsync("alice", id, Ct);
        Assert.Equal("Control level", Assert.Single(view!.SettingChanges!).Setting);
    }

    [Fact]
    public async Task Saying_what_it_already_is_changes_and_records_nothing()
    {
        var id = await StartAsync(ChatControlLevel.OwnAndSelected, ["WI-1"], ["read", "ild"]);

        await NewService().UpdateSettingsAsync("alice", id,
            new ChatSettingsUpdate(ChatControlLevel.OwnAndSelected, ["ild", "read"], ["WI-1"], ["WI-3"]), Ct);

        using var ctx = _db.Fresh();
        Assert.Empty(ctx.ChatSettingChanges);
        _notifier.Verify(n => n.SettingsChangedAsync(It.IsAny<string>(), It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Items_are_added_to_and_removed_from_the_list_and_the_change_records_the_whole_list()
    {
        var id = await StartAsync(ChatControlLevel.OwnAndSelected, ["WI-1"]);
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
        var id = await StartAsync(ChatControlLevel.OwnAndSelected, ["WI-1"]);
        _db.Context.ChatControlledWorkItems.Add(new ChatControlledWorkItem
        {
            Id = Guid.NewGuid(), ChatSessionId = id, WorkItemId = "WI-404", AddedAt = DateTime.UtcNow.AddMinutes(1),
        });
        await _db.Context.SaveChangesAsync(Ct);
        var svc = NewService();

        var items = (await svc.GetByIdAsync("alice", id, Ct))!.ControlledItems!;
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
        var id = await StartAsync(ChatControlLevel.OwnAndSelected, ["WI-1"]);
        Exception failure = timesOut ? new TaskCanceledException("timed out") : new HttpRequestException("down");

        var item = Assert.Single((await NewService(readFails: failure).GetByIdAsync("alice", id, Ct))!.ControlledItems!);

        Assert.Equal(("WI-1", null, false), (item.WorkItemId, item.Title, item.Gone));
    }

    [Fact]
    public async Task Adding_a_work_item_that_does_not_exist_is_refused()
    {
        var id = await StartAsync(ChatControlLevel.OwnAndSelected);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NewService().UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(AddWorkItemIds: ["WI-404"]), Ct));
        Assert.Empty(StoredList(id));
    }

    [Fact]
    public async Task Changing_the_tool_groups_is_stored_and_recorded()
    {
        var id = await StartAsync(tools: ["read", "ild"]);

        await NewService().UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(Tools: ["read", "write", "ild", "repositories"]), Ct);

        Assert.Equal("read,write,ild,repositories", Stored(id).ToolAllowlistCsv);
        using var ctx = _db.Fresh();
        var change = Assert.Single(ctx.ChatSettingChanges);
        Assert.Equal(("Tools", "read, ild", "read, write, ild, repositories"), (change.Setting, change.OldValue, change.NewValue));
    }

    [Fact]
    public async Task Another_users_chat_or_an_unknown_one_is_not_found()
    {
        var id = await StartAsync();
        var svc = NewService();

        Assert.False(await svc.UpdateSettingsAsync("bob", id, new ChatSettingsUpdate(Level: ChatControlLevel.All), Ct));
        Assert.False(await svc.UpdateSettingsAsync("alice", Guid.NewGuid(), new ChatSettingsUpdate(Level: ChatControlLevel.All), Ct));
        Assert.Equal(ChatControlLevel.CreateAndPropose, Stored(id).ControlLevel);
    }

    [Fact]
    public async Task A_change_made_while_a_turn_holds_the_chat_survives_that_turns_save()
    {
        var id = await StartAsync();
        // The turn's own tracked copy of the chat, loaded before the operator changes anything.
        var turnCopy = await _db.Context.ChatSessions.FirstAsync(c => c.Id == id, Ct);
        using var requestContext = _db.Fresh();

        await NewService(requestContext).UpdateSettingsAsync("alice", id,
            new ChatSettingsUpdate(ChatControlLevel.All, ["read"]), Ct);
        turnCopy.UpdatedAt = DateTime.UtcNow;
        await _db.Context.SaveChangesAsync(Ct);

        var stored = Stored(id);
        Assert.Equal(ChatControlLevel.All, stored.ControlLevel);
        Assert.Equal("read", stored.ToolAllowlistCsv);
    }

    [Fact]
    public async Task Deleting_the_chat_removes_its_list_and_its_setting_lines()
    {
        var id = await StartAsync(ChatControlLevel.OwnAndSelected, ["WI-1"]);
        var svc = NewService();
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(Level: ChatControlLevel.All), Ct);

        Assert.True(await svc.DeleteAsync("alice", id, Ct));

        using var ctx = _db.Fresh();
        Assert.Empty(ctx.ChatControlledWorkItems);
        Assert.Empty(ctx.ChatSettingChanges);
    }

    [Fact]
    public async Task The_history_row_carries_the_level()
    {
        await StartAsync(ChatControlLevel.All);

        var row = Assert.Single(await NewService().ListForUserAsync("alice", Ct));

        Assert.Equal(ChatControlLevel.All, row.ControlLevel);
    }

    [Fact]
    public void Existing_chats_migrate_to_level_one_and_keep_their_tool_groups()
    {
        var up = new ILD.Data.Migrations.AddChatControlLevel().UpOperations;

        var column = Assert.Single(up.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.AddColumnOperation>(),
            o => o.Table == "ChatSessions");
        Assert.Equal("ControlLevel", column.Name);
        Assert.Equal((int)ChatControlLevel.CreateAndPropose, column.DefaultValue);
        Assert.DoesNotContain(up, o => o is Microsoft.EntityFrameworkCore.Migrations.Operations.AlterColumnOperation
            or Microsoft.EntityFrameworkCore.Migrations.Operations.DropColumnOperation
            or Microsoft.EntityFrameworkCore.Migrations.Operations.UpdateDataOperation);
    }

    // ── allow creating work items ────────────────────────────────────────────

    [Fact]
    public async Task A_chat_may_create_work_items_unless_started_without()
    {
        var provider = await SeedProviderAsync();
        var plain = await NewService().StartAsync("alice", provider.Id, ["ild"], Ct);
        var on = await StartAsync(ChatControlLevel.All);
        var off = await StartAsync(ChatControlLevel.All, allowCreate: false);

        Assert.True(Stored(plain.Id).AllowCreateWorkItems);
        Assert.True(Stored(on).AllowCreateWorkItems);
        Assert.False(Stored(off).AllowCreateWorkItems);
        Assert.True(plain.AllowCreateWorkItems);
        Assert.False((await NewService().GetByIdAsync("alice", off, Ct))!.AllowCreateWorkItems);
    }

    [Fact]
    public async Task Turning_creating_off_and_on_is_stored_recorded_and_announced()
    {
        var id = await StartAsync(ChatControlLevel.OwnAndSelected);
        var svc = NewService();

        Assert.True(await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(AllowCreateWorkItems: false), Ct));
        Assert.False(Stored(id).AllowCreateWorkItems);
        Assert.Equal(ChatControlLevel.OwnAndSelected, Stored(id).ControlLevel);
        // Saying what it already is records nothing more.
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(AllowCreateWorkItems: false), Ct);
        Assert.True(await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(AllowCreateWorkItems: true), Ct));

        Assert.True(Stored(id).AllowCreateWorkItems);
        using var ctx = _db.Fresh();
        var changes = ctx.ChatSettingChanges.Where(c => c.ChatSessionId == id).AsEnumerable().OrderBy(c => c.At).ToList();
        Assert.Equal(2, changes.Count);
        Assert.Equal(("Create work items", "Allowed", "Not allowed"), (changes[0].Setting, changes[0].OldValue, changes[0].NewValue));
        Assert.Equal(("Create work items", "Not allowed", "Allowed"), (changes[1].Setting, changes[1].OldValue, changes[1].NewValue));
        _notifier.Verify(n => n.SettingsChangedAsync("alice", id), Times.Exactly(2));
    }

    [Fact]
    public async Task Only_the_owner_can_turn_creating_off()
    {
        var id = await StartAsync();

        Assert.False(await NewService().UpdateSettingsAsync("bob", id, new ChatSettingsUpdate(AllowCreateWorkItems: false), Ct));

        Assert.True(Stored(id).AllowCreateWorkItems);
        using var ctx = _db.Fresh();
        Assert.Empty(ctx.ChatSettingChanges);
    }

    [Fact]
    public async Task The_agent_is_told_on_each_turn_that_creating_is_off_and_not_once_it_is_on()
    {
        var id = await StartAsync(ChatControlLevel.All, allowCreate: false);
        var adapter = new RecordingChatAdapter();

        await NewService(_db.Fresh(), adapter).ExecuteTurnAsync(id, Guid.NewGuid(), "first", CancellationToken.None);
        await NewService(_db.Fresh()).UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(AllowCreateWorkItems: true), Ct);
        await NewService(_db.Fresh(), adapter).ExecuteTurnAsync(id, Guid.NewGuid(), "second", CancellationToken.None);

        Assert.Contains("not allowed this chat to create work items", adapter.Prompts[0]);
        Assert.DoesNotContain("create work items", adapter.Prompts[1]);
    }

    [Fact]
    public void Existing_chats_migrate_allowed_to_create_work_items()
    {
        var up = new ILD.Data.Migrations.AddChatAllowCreateWorkItems().UpOperations;

        var column = Assert.Single(up.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.AddColumnOperation>());
        Assert.Equal(("ChatSessions", "AllowCreateWorkItems", false), (column.Table, column.Name, column.IsNullable));
        Assert.Equal(true, column.DefaultValue);
        Assert.Single(up);
    }

    [Fact]
    public async Task The_policy_lets_a_chat_create_only_while_its_setting_allows_it()
    {
        var id = await StartAsync(ChatControlLevel.All);
        var policy = new ChatControlPolicy(_db.Context);
        var svc = NewService(_db.Fresh());

        Assert.True(await policy.MayCreateWorkItemsAsync(ChatCaller(id)));
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(AllowCreateWorkItems: false), Ct);
        Assert.False(await policy.MayCreateWorkItemsAsync(ChatCaller(id)));
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(AllowCreateWorkItems: true), Ct);
        Assert.True(await policy.MayCreateWorkItemsAsync(ChatCaller(id)));
    }

    [Fact]
    public async Task The_create_setting_limits_only_chats()
    {
        var policy = new ChatControlPolicy(_db.Context);

        Assert.False(await policy.MayCreateWorkItemsAsync(ChatCaller(Guid.NewGuid())));
        Assert.True(await policy.MayCreateWorkItemsAsync(new AgentCaller(true, false, "run", Guid.NewGuid(), null, null)));
        Assert.True(await policy.MayCreateWorkItemsAsync(new AgentCaller(true, true, "grant", Guid.NewGuid(), "workitems", null)));
        Assert.True(await policy.MayCreateWorkItemsAsync(new AgentCaller(false, false, null, null, null, "alice")));
    }

    // ── the policy ───────────────────────────────────────────────────────────

    private static AgentCaller ChatCaller(Guid id) => new(true, false, "chat", id, null, null);

    [Theory]
    [InlineData(ChatControlLevel.CreateAndPropose, "own", false)]
    [InlineData(ChatControlLevel.CreateAndPropose, "listed", false)]
    [InlineData(ChatControlLevel.CreateAndPropose, "other", false)]
    [InlineData(ChatControlLevel.OwnAndSelected, "own", true)]
    [InlineData(ChatControlLevel.OwnAndSelected, "listed", true)]
    [InlineData(ChatControlLevel.OwnAndSelected, "other", false)]
    [InlineData(ChatControlLevel.OwnAndSelected, "another-chats", false)]
    [InlineData(ChatControlLevel.OwnAndSelected, "a-runs", false)]
    [InlineData(ChatControlLevel.All, "own", true)]
    [InlineData(ChatControlLevel.All, "listed", true)]
    [InlineData(ChatControlLevel.All, "other", true)]
    public async Task The_policy_follows_the_level_and_whether_the_item_is_own_or_listed(ChatControlLevel level, string kind, bool expected)
    {
        var id = await StartAsync(level, ["WI-1"]);
        var item = kind switch
        {
            "own" => new WorkItemView { Id = "WI-2", CreatedByChatSessionId = id },
            "listed" => new WorkItemView { Id = "WI-1" },
            "another-chats" => new WorkItemView { Id = "WI-2", CreatedByChatSessionId = Guid.NewGuid() },
            "a-runs" => new WorkItemView { Id = "WI-2", CreatedByLoopRunId = Guid.NewGuid() },
            _ => new WorkItemView { Id = "WI-2" },
        };

        Assert.Equal(expected, await new ChatControlPolicy(_db.Context).MayControlAsync(ChatCaller(id), item));
    }

    [Fact]
    public async Task A_change_between_two_checks_takes_effect_at_the_second()
    {
        var id = await StartAsync(ChatControlLevel.OwnAndSelected, ["WI-1"]);
        var policy = new ChatControlPolicy(_db.Context);
        var item = new WorkItemView { Id = "WI-1" };
        var svc = NewService(_db.Fresh());

        Assert.True(await policy.MayControlAsync(ChatCaller(id), item));
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(RemoveWorkItemIds: ["WI-1"]), Ct);
        Assert.False(await policy.MayControlAsync(ChatCaller(id), item));
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(Level: ChatControlLevel.All), Ct);
        Assert.True(await policy.MayControlAsync(ChatCaller(id), item));
        await svc.UpdateSettingsAsync("alice", id, new ChatSettingsUpdate(Level: ChatControlLevel.CreateAndPropose), Ct);
        Assert.False(await policy.MayControlAsync(ChatCaller(id), item));
    }

    [Fact]
    public async Task Only_a_chat_that_exists_can_control_anything()
    {
        var policy = new ChatControlPolicy(_db.Context);
        var item = new WorkItemView { Id = "WI-1" };

        Assert.False(await policy.MayControlAsync(ChatCaller(Guid.NewGuid()), item));
        Assert.False(await policy.MayControlAsync(new AgentCaller(true, false, "run", Guid.NewGuid(), null, null), item));
        Assert.False(await policy.MayControlAsync(new AgentCaller(false, false, null, null, null, "alice"), item));
    }
}
