using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Migrations;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

/// <summary>
/// The migration's copy of the old chat control level, allow-create flag, grant scope and controlled list into the actor
/// permissions (ADR-0047, ADR-0050), run on the test database after the old columns are put back.
/// </summary>
public sealed class ActorPermissionsMigrationTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task AddOldColumnsAsync()
    {
        await _db.Context.Database.ExecuteSqlRawAsync("ALTER TABLE \"ChatSessions\" ADD COLUMN \"ControlLevel\" INTEGER NOT NULL DEFAULT 1", Ct);
        await _db.Context.Database.ExecuteSqlRawAsync("ALTER TABLE \"ChatSessions\" ADD COLUMN \"AllowCreateWorkItems\" INTEGER NOT NULL DEFAULT 1", Ct);
        await _db.Context.Database.ExecuteSqlRawAsync("ALTER TABLE \"ExternalAgentGrants\" ADD COLUMN \"Scope\" INTEGER NOT NULL DEFAULT 0", Ct);
        await _db.Context.Database.ExecuteSqlRawAsync(
            "CREATE TABLE \"ChatControlledWorkItems\" (\"Id\" TEXT PRIMARY KEY, \"ChatSessionId\" TEXT, \"WorkItemId\" TEXT, \"AddedAt\" TEXT)", Ct);
    }

    private async Task<Guid> ChatAsync(int level, bool allowCreate)
    {
        var chat = new ChatSession
        {
            Id = Guid.NewGuid(), UserId = "alice", AiProviderId = Guid.NewGuid(), ProviderType = "claude-code",
            ToolAllowlistCsv = "ild", ScratchPath = "/tmp/ild-test-migration", CreatedAt = DateTime.UtcNow, Permissions = ActorPermissions.AllOff(),
        };
        _db.Context.ChatSessions.Add(chat);
        await _db.Context.SaveChangesAsync(Ct);
        await _db.Context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"ChatSessions\" SET \"ControlLevel\" = {level}, \"AllowCreateWorkItems\" = {allowCreate} WHERE \"Id\" = {chat.Id}", Ct);
        return chat.Id;
    }

    private async Task<Guid> GrantAsync(int scope)
    {
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(), Name = $"g{scope}", TokenHash = Guid.NewGuid().ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = ActorPermissions.AllOff(),
        };
        _db.Context.ExternalAgentGrants.Add(grant);
        await _db.Context.SaveChangesAsync(Ct);
        await _db.Context.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"ExternalAgentGrants\" SET \"Scope\" = {scope} WHERE \"Id\" = {grant.Id}", Ct);
        return grant.Id;
    }

    private static void Expect(ActorPermissions actual, ActorPermissionState act, ActorPermissionState create, ActorPermissionState control,
        ActorPermissionState answer, ActorPermissionState variables, ActorPermissionState templates, ActorScope scope)
        => Assert.Equal((act, create, control, answer, variables, templates, scope),
            (actual.ActOnWorkItems, actual.CreateWorkItems, actual.ControlRuns, actual.AnswerRuns, actual.ChangeGlobalVariables, actual.ChangeLoopTemplates, actual.Scope));

    [Theory]
    [InlineData(0, true, ActorPermissionState.Allow, ActorPermissionState.Ask, ActorScope.Own)]
    [InlineData(7, false, ActorPermissionState.Off, ActorPermissionState.Ask, ActorScope.Own)]
    [InlineData(1, true, ActorPermissionState.Allow, ActorPermissionState.Ask, ActorScope.Own)]
    [InlineData(1, false, ActorPermissionState.Off, ActorPermissionState.Ask, ActorScope.Own)]
    [InlineData(2, true, ActorPermissionState.Allow, ActorPermissionState.Allow, ActorScope.Selected)]
    [InlineData(2, false, ActorPermissionState.Off, ActorPermissionState.Allow, ActorScope.Selected)]
    [InlineData(3, true, ActorPermissionState.Allow, ActorPermissionState.Allow, ActorScope.All)]
    [InlineData(3, false, ActorPermissionState.Off, ActorPermissionState.Allow, ActorScope.All)]
    public async Task A_chat_keeps_what_its_level_and_its_create_flag_allowed(int level, bool allowCreate, ActorPermissionState create, ActorPermissionState control, ActorScope scope)
    {
        await AddOldColumnsAsync();
        var chat = await ChatAsync(level, allowCreate);

        await _db.Context.Database.ExecuteSqlRawAsync(ActorPermissionsFromOldSettings.Sql, Ct);

        using var ctx = _db.Fresh();
        var stored = (await ctx.ChatSessions.AsNoTracking().SingleAsync(c => c.Id == chat, Ct)).Permissions;
        Expect(stored, ActorPermissionState.Allow, create, control, control, ActorPermissionState.Ask, ActorPermissionState.Ask, scope);
    }

    [Theory]
    [InlineData(0, ActorPermissionState.Allow, ActorPermissionState.Ask, ActorPermissionState.Ask, ActorScope.Own)]
    [InlineData(1, ActorPermissionState.Off, ActorPermissionState.Off, ActorPermissionState.Off, ActorScope.Own)]
    [InlineData(2, ActorPermissionState.Allow, ActorPermissionState.Allow, ActorPermissionState.Ask, ActorScope.All)]
    public async Task A_grant_keeps_what_its_scope_allowed(int oldScope, ActorPermissionState act, ActorPermissionState control, ActorPermissionState variables, ActorScope scope)
    {
        await AddOldColumnsAsync();
        var grant = await GrantAsync(oldScope);

        await _db.Context.Database.ExecuteSqlRawAsync(ActorPermissionsFromOldSettings.Sql, Ct);

        using var ctx = _db.Fresh();
        var stored = (await ctx.ExternalAgentGrants.AsNoTracking().SingleAsync(g => g.Id == grant, Ct)).Permissions;
        Expect(stored, act, act, control, control, variables, variables, scope);
    }

    [Fact]
    public async Task A_schedule_keeps_acting_and_creating_and_asks_to_control_and_answer_as_the_chats_it_started_did()
    {
        await AddOldColumnsAsync();
        var schedule = new ChatSchedule
        {
            Id = Guid.NewGuid(), UserId = "alice", Name = "nightly", Prompt = "Check.", CronExpression = "0 3 * * *", TimeZone = "UTC",
            RepositoryScope = ChatScheduleRepositoryScope.All, CreatedAt = DateTime.UtcNow, Permissions = ActorPermissions.AllOff(),
        };
        _db.Context.ChatSchedules.Add(schedule);
        await _db.Context.SaveChangesAsync(Ct);

        await _db.Context.Database.ExecuteSqlRawAsync(ActorPermissionsFromOldSettings.Sql, Ct);

        using var ctx = _db.Fresh();
        var stored = (await ctx.ChatSchedules.AsNoTracking().SingleAsync(s => s.Id == schedule.Id, Ct)).Permissions;
        Expect(stored, ActorPermissionState.Allow, ActorPermissionState.Allow, ActorPermissionState.Ask, ActorPermissionState.Ask,
            ActorPermissionState.Ask, ActorPermissionState.Ask, ActorScope.Own);
    }

    [Fact]
    public async Task The_controlled_list_of_a_chat_becomes_its_selected_list()
    {
        await AddOldColumnsAsync();
        var chat = await ChatAsync(2, true);
        var added = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        await _db.Context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"ChatControlledWorkItems\" (\"Id\", \"ChatSessionId\", \"WorkItemId\", \"AddedAt\") VALUES ({Guid.NewGuid()}, {chat}, 'WI-1', {added}), ({Guid.NewGuid()}, {chat}, 'WI-2', {added})", Ct);

        await _db.Context.Database.ExecuteSqlRawAsync(ActorPermissionsFromOldSettings.Sql, Ct);

        using var ctx = _db.Fresh();
        var list = await ctx.ActorSelectedWorkItems.AsNoTracking().Where(i => i.ChatSessionId == chat).OrderBy(i => i.WorkItemId).ToListAsync(Ct);
        Assert.Equal(["WI-1", "WI-2"], list.Select(i => i.WorkItemId));
        Assert.All(list, i => Assert.Null(i.ExternalAgentGrantId));
    }

    [Fact]
    public void The_migration_runs_the_copy_and_the_next_one_drops_what_it_copied_from()
    {
        var add = new ILD.Data.Migrations.AddActorPermissions().UpOperations;
        var drop = new ILD.Data.Migrations.DropOldActorSettings().UpOperations;

        Assert.Contains(add, o => o is Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation s && s.Sql == ActorPermissionsFromOldSettings.Sql);
        Assert.DoesNotContain(add, o => o is Microsoft.EntityFrameworkCore.Migrations.Operations.DropColumnOperation
            or Microsoft.EntityFrameworkCore.Migrations.Operations.DropTableOperation);
        Assert.Contains(drop, o => o is Microsoft.EntityFrameworkCore.Migrations.Operations.DropTableOperation { Name: "ChatControlledWorkItems" });
    }

    [Fact]
    public async Task The_way_back_restores_scope_level_and_list_from_the_permissions_and_never_widens_a_grant()
    {
        await AddOldColumnsAsync();
        async Task<Guid> GrantWith(Action<ActorPermissions> set)
        {
            var permissions = ActorPermissions.AllOff();
            set(permissions);
            var grant = new ExternalAgentGrant
            {
                Id = Guid.NewGuid(), Name = Guid.NewGuid().ToString(), TokenHash = Guid.NewGuid().ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = permissions,
            };
            _db.Context.ExternalAgentGrants.Add(grant);
            await _db.Context.SaveChangesAsync(Ct);
            return grant.Id;
        }
        var readOnly = await GrantWith(_ => { });
        var asks = await GrantWith(p => p.ActOnWorkItems = ActorPermissionState.Ask);
        var full = await GrantWith(p => { p.ActOnWorkItems = ActorPermissionState.Allow; p.CreateWorkItems = ActorPermissionState.Allow; });
        var controlsOwn = await GrantWith(p => { p.ActOnWorkItems = ActorPermissionState.Allow; p.CreateWorkItems = ActorPermissionState.Allow; p.ControlRuns = ActorPermissionState.Allow; });
        var actsEverywhere = await GrantWith(p => { p.ActOnWorkItems = ActorPermissionState.Allow; p.CreateWorkItems = ActorPermissionState.Allow; p.Scope = ActorScope.All; });
        var controlsEverywhere = await GrantWith(p => { p.ActOnWorkItems = ActorPermissionState.Allow; p.CreateWorkItems = ActorPermissionState.Allow; p.ControlRuns = ActorPermissionState.Allow; p.AnswerRuns = ActorPermissionState.Allow; p.Scope = ActorScope.All; });
        var controlsEverywhereWithoutAnswering = await GrantWith(p => { p.ActOnWorkItems = ActorPermissionState.Allow; p.CreateWorkItems = ActorPermissionState.Allow; p.ControlRuns = ActorPermissionState.Allow; p.AnswerRuns = ActorPermissionState.Ask; p.Scope = ActorScope.All; });
        var actsWithoutCreating = await GrantWith(p => p.ActOnWorkItems = ActorPermissionState.Allow);
        var controlsEverywhereWithoutCreating = await GrantWith(p => { p.ActOnWorkItems = ActorPermissionState.Allow; p.ControlRuns = ActorPermissionState.Allow; p.Scope = ActorScope.All; });
        var chat = await ChatAsync(1, true);
        _db.Context.ChatSessions.Single(c => c.Id == chat).Permissions = new ActorPermissions
        {
            ActOnWorkItems = ActorPermissionState.Allow, CreateWorkItems = ActorPermissionState.Off, ControlRuns = ActorPermissionState.Allow, AnswerRuns = ActorPermissionState.Allow, Scope = ActorScope.Selected,
        };
        _db.Context.ActorSelectedWorkItems.Add(new ActorSelectedWorkItem { Id = Guid.NewGuid(), ChatSessionId = chat, WorkItemId = "WI-1", AddedAt = DateTime.UtcNow });
        var notAnswering = await ChatAsync(1, true);
        _db.Context.ChatSessions.Single(c => c.Id == notAnswering).Permissions = new ActorPermissions
        {
            ActOnWorkItems = ActorPermissionState.Allow, ControlRuns = ActorPermissionState.Allow, AnswerRuns = ActorPermissionState.Ask, Scope = ActorScope.All,
        };
        var notActing = await ChatAsync(1, true);
        _db.Context.ChatSessions.Single(c => c.Id == notActing).Permissions = new ActorPermissions { ControlRuns = ActorPermissionState.Allow, Scope = ActorScope.All };
        _db.Context.ActorSelectedWorkItems.Add(new ActorSelectedWorkItem { Id = Guid.NewGuid(), ChatSessionId = notActing, WorkItemId = "WI-2", AddedAt = DateTime.UtcNow });
        await _db.Context.SaveChangesAsync(Ct);

        await _db.Context.Database.ExecuteSqlRawAsync(ActorPermissionsToOldSettings.Sql, Ct);

        async Task<int> ScopeOf(Guid id) => (await _db.Context.Database.SqlQuery<int>($"SELECT \"Scope\" AS \"Value\" FROM \"ExternalAgentGrants\" WHERE \"Id\" = {id}").ToListAsync(Ct)).Single();
        var scopes = new List<int>
        {
            await ScopeOf(readOnly), await ScopeOf(asks), await ScopeOf(full), await ScopeOf(controlsOwn), await ScopeOf(actsEverywhere), await ScopeOf(controlsEverywhere),
            await ScopeOf(actsWithoutCreating), await ScopeOf(controlsEverywhereWithoutCreating), await ScopeOf(controlsEverywhereWithoutAnswering),
        };
        // Full created and edited only what it made and Control reached every item, so a grant that could do less or more never comes back as one it was not.
        Assert.Equal(new List<int> { 1, 1, 0, 0, 1, 2, 1, 1, 1 }, scopes);
        Assert.Equal(2, (await _db.Context.Database.SqlQuery<int>($"SELECT \"ControlLevel\" AS \"Value\" FROM \"ChatSessions\" WHERE \"Id\" = {chat}").ToListAsync(Ct)).Single());
        Assert.Equal(0, (await _db.Context.Database.SqlQuery<int>($"SELECT CASE WHEN \"AllowCreateWorkItems\" THEN 1 ELSE 0 END AS \"Value\" FROM \"ChatSessions\" WHERE \"Id\" = {chat}").ToListAsync(Ct)).Single());
        Assert.Equal("WI-1", (await _db.Context.Database.SqlQuery<string>($"SELECT \"WorkItemId\" AS \"Value\" FROM \"ChatControlledWorkItems\" WHERE \"ChatSessionId\" = {chat}").ToListAsync(Ct)).Single());
        // A chat that controls runs but may only ask to answer them was never able to answer outright.
        Assert.Equal(1, (await _db.Context.Database.SqlQuery<int>($"SELECT \"ControlLevel\" AS \"Value\" FROM \"ChatSessions\" WHERE \"Id\" = {notAnswering}").ToListAsync(Ct)).Single());
        // A chat that may not act is not raised to a level that does, and its list is not carried over.
        Assert.Equal(1, (await _db.Context.Database.SqlQuery<int>($"SELECT \"ControlLevel\" AS \"Value\" FROM \"ChatSessions\" WHERE \"Id\" = {notActing}").ToListAsync(Ct)).Single());
        Assert.Empty(await _db.Context.Database.SqlQuery<string>($"SELECT \"WorkItemId\" AS \"Value\" FROM \"ChatControlledWorkItems\" WHERE \"ChatSessionId\" = {notActing}").ToListAsync(Ct));
        Assert.Contains(new ILD.Data.Migrations.DropOldActorSettings().DownOperations,
            o => o is Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation s && s.Sql == ActorPermissionsToOldSettings.Sql);
    }
}
