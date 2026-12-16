using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace ILD.Tests;

/// <summary>
/// The SimplifyPermissions migration's copy of the six actor permissions into the three that replace them (ADR-0051), run on the test
/// database with the old columns put back, and the copy back that never widens anything. The migration writes the new values into the
/// two columns it then renames, so those are read under their old names here.
/// </summary>
public sealed class ActorPermissionsMigrationTests : IDisposable
{
    private static readonly string[] States = ["off", "ask", "allow"];
    private static readonly string[] Tables = ["ChatSessions", "ExternalAgentGrants", "ChatSchedules"];

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task ExecAsync(string sql)
    {
        await using var command = _db.Context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<List<string>> ColumnsOfAsync(string sql)
    {
        await using var command = _db.Context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<string>();
        while (await reader.ReadAsync(Ct)) values.Add(reader.GetString(0));
        return values;
    }

    private async Task AddOldColumnsAsync()
    {
        foreach (var table in Tables)
            foreach (var column in new[] { "ActOnWorkItems", "ControlRuns", "AnswerRuns", "ChangeGlobalVariables", "ChangeLoopTemplates" })
                await ExecAsync($"ALTER TABLE \"{table}\" ADD COLUMN \"Permissions_{column}\" TEXT NOT NULL DEFAULT 'off'");
    }

    private async Task<Guid> AddAsync(string table, ActorPermissions kept)
    {
        var id = Guid.NewGuid();
        switch (table)
        {
            case "ChatSessions":
                _db.Context.ChatSessions.Add(new ChatSession
                {
                    Id = id, UserId = "alice", AiProviderId = Guid.NewGuid(), ProviderType = "claude-code", ToolAllowlistCsv = "ild",
                    ScratchPath = "/tmp/ild-test-migration", CreatedAt = DateTime.UtcNow, Permissions = kept,
                });
                break;
            case "ExternalAgentGrants":
                _db.Context.ExternalAgentGrants.Add(new ExternalAgentGrant
                {
                    Id = id, Name = id.ToString(), TokenHash = id.ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = kept,
                });
                break;
            default:
                _db.Context.ChatSchedules.Add(new ChatSchedule
                {
                    Id = id, UserId = "alice", Name = id.ToString(), Prompt = "Check.", CronExpression = "0 3 * * *", TimeZone = "UTC",
                    RepositoryScope = ChatScheduleRepositoryScope.All, CreatedAt = DateTime.UtcNow, Permissions = kept,
                });
                break;
        }
        await _db.Context.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<Guid> OldRowAsync(
        string table, string act, string control, string answer, string variables = "ask", string templates = "ask", ActorScope scope = ActorScope.Selected)
    {
        var id = await AddAsync(table, new ActorPermissions { CreateWorkItems = ActorPermissionState.Allow, Scope = scope });
        await ExecAsync(
            $"UPDATE \"{table}\" SET \"Permissions_ActOnWorkItems\" = '{act}', \"Permissions_ControlRuns\" = '{control}', \"Permissions_AnswerRuns\" = '{answer}', " +
            $"\"Permissions_ChangeGlobalVariables\" = '{variables}', \"Permissions_ChangeLoopTemplates\" = '{templates}' WHERE lower(\"Id\") = '{id}'");
        return id;
    }

    private async Task<string> ColumnAsync(string table, string column, Guid id)
        => (await ColumnsOfAsync($"SELECT \"Permissions_{column}\" FROM \"{table}\" WHERE lower(\"Id\") = '{id}'")).Single();

    private static string Least(params string[] states) => States[states.Min(s => Array.IndexOf(States, s))];

    public static IEnumerable<object[]> Triples()
        => from table in Tables from act in States from control in States from answer in States select new object[] { table, act, control, answer };

    [Theory]
    [MemberData(nameof(Triples))]
    public async Task Edit_is_the_old_act_and_manage_runs_the_least_of_act_control_and_answer_so_nothing_is_widened(string table, string act, string control, string answer)
    {
        await AddOldColumnsAsync();
        var id = await OldRowAsync(table, act, control, answer, scope: ActorScope.Own);

        await ExecAsync(ActorPermissionsSimplified.UpSql);

        var expectedManage = table == "ChatSchedules" && (act, control, answer) == ("allow", "off", "off") ? "ask" : Least(act, control, answer);
        Assert.Equal(act, await ColumnAsync(table, "ChangeLoopTemplates", id));
        Assert.Equal(expectedManage, await ColumnAsync(table, "ControlRuns", id));
    }

    public static IEnumerable<object[]> WiderScopes()
        => from table in Tables from scope in new[] { ActorScope.Selected, ActorScope.All } from act in States select new object[] { table, scope, act };

    [Theory]
    [MemberData(nameof(WiderScopes))]
    public async Task Edit_asks_for_a_scope_wider_than_own_since_act_only_edited_the_actors_own_items_and_off_stays_off(string table, ActorScope scope, string act)
    {
        await AddOldColumnsAsync();
        var id = await OldRowAsync(table, act, "allow", "allow", scope: scope);

        await ExecAsync(ActorPermissionsSimplified.UpSql);

        Assert.Equal(act == "off" ? "off" : "ask", await ColumnAsync(table, "ChangeLoopTemplates", id));
    }


    [Fact]
    public async Task A_schedule_that_holds_what_the_first_migration_wrote_asks_to_manage_runs_and_a_grant_or_a_chat_with_the_same_values_is_off()
    {
        await AddOldColumnsAsync();
        var schedule = await OldRowAsync("ChatSchedules", "allow", "off", "off");
        var chat = await OldRowAsync("ChatSessions", "allow", "off", "off");
        var grant = await OldRowAsync("ExternalAgentGrants", "allow", "off", "off");

        await ExecAsync(ActorPermissionsSimplified.UpSql);

        Assert.Equal("ask", await ColumnAsync("ChatSchedules", "ControlRuns", schedule));
        Assert.Equal("off", await ColumnAsync("ChatSessions", "ControlRuns", chat));
        Assert.Equal("off", await ColumnAsync("ExternalAgentGrants", "ControlRuns", grant));
    }

    [Fact]
    public async Task Create_and_scope_are_kept_and_a_row_of_scope_own_that_allowed_everything_still_allows_edit_and_manage_runs()
    {
        await AddOldColumnsAsync();
        var id = await OldRowAsync("ChatSessions", "allow", "allow", "allow", variables: "allow", templates: "allow", scope: ActorScope.Own);

        await ExecAsync(ActorPermissionsSimplified.UpSql);

        using var ctx = _db.Fresh();
        var stored = (await ctx.ChatSessions.AsNoTracking().SingleAsync(c => c.Id == id, Ct)).Permissions;
        Assert.Equal((ActorPermissionState.Allow, ActorScope.Own), (stored.CreateWorkItems, stored.Scope));
        Assert.Equal(("allow", "allow"), (await ColumnAsync("ChatSessions", "ChangeLoopTemplates", id), await ColumnAsync("ChatSessions", "ControlRuns", id)));
    }

    [Theory]
    [InlineData("ChatSessions")]
    [InlineData("ExternalAgentGrants")]
    [InlineData("ChatSchedules")]
    public async Task The_way_back_never_widens_act_is_the_least_of_edit_and_manage_control_and_answer_are_manage_and_a_change_asks(string table)
    {
        foreach (var edit in States)
            foreach (var manage in States)
                await AddAsync(table, new ActorPermissions
                {
                    CreateWorkItems = ActorPermissionState.Allow,
                    EditWorkItems = Enum.Parse<ActorPermissionState>(edit, true), ManageRuns = Enum.Parse<ActorPermissionState>(manage, true),
                });
        foreach (var each in new[] { "ChatSessions", "ExternalAgentGrants", "ChatSchedules" })
        {
            foreach (var column in new[] { "ActOnWorkItems", "AnswerRuns", "ChangeGlobalVariables" })
                await ExecAsync($"ALTER TABLE \"{each}\" ADD COLUMN \"Permissions_{column}\" TEXT NOT NULL DEFAULT 'off'");
            await ExecAsync($"ALTER TABLE \"{each}\" RENAME COLUMN \"Permissions_EditWorkItems\" TO \"Permissions_ChangeLoopTemplates\"");
            await ExecAsync($"ALTER TABLE \"{each}\" RENAME COLUMN \"Permissions_ManageRuns\" TO \"Permissions_ControlRuns\"");
        }

        await ExecAsync(ActorPermissionsSimplified.DownSql);

        var rows = (await ColumnsOfAsync(
            $"SELECT \"Permissions_ActOnWorkItems\" || '|' || \"Permissions_ControlRuns\" || '|' || \"Permissions_AnswerRuns\" || '|' || " +
            $"\"Permissions_ChangeGlobalVariables\" || '|' || \"Permissions_ChangeLoopTemplates\" FROM \"{table}\"")).Select(BackRow.Parse).ToList();
        Assert.Equal(9, rows.Count);
        Assert.All(rows, r => Assert.Equal(("ask", "ask", r.Control), (r.Variables, r.Templates, r.Answer)));
        Assert.Equal(
            States.SelectMany(edit => States.Select(manage => Least(edit, manage))).Order().ToList(),
            rows.Select(r => r.Act).Order().ToList());
        Assert.All(rows, r => Assert.True(Array.IndexOf(States, r.Act) <= Array.IndexOf(States, r.Control)));
    }

    public sealed record BackRow(string Act, string Control, string Answer, string Variables, string Templates)
    {
        public static BackRow Parse(string row)
        {
            var parts = row.Split('|');
            return new(parts[0], parts[1], parts[2], parts[3], parts[4]);
        }
    }

    [Fact]
    public void The_migration_copies_before_it_renames_and_drops_and_copies_back_after_it_has_put_the_old_columns_back()
    {
        var migration = new SimplifyPermissions();

        var up = migration.UpOperations.ToList();
        var copy = up.FindIndex(o => o is SqlOperation s && s.Sql == ActorPermissionsSimplified.UpSql);
        Assert.Equal(0, copy);
        Assert.DoesNotContain(up.Take(copy), o => o is DropColumnOperation or RenameColumnOperation);
        Assert.Contains(up, o => o is DropColumnOperation { Table: "Repositories", Name: "DefaultWorkItemPermissions_Edit" });
        Assert.Contains(up, o => o is AddColumnOperation { Table: "Repositories", Name: "DefaultWorkItemPermissions_CreateWorkItems", DefaultValue: "allow" });
        foreach (var table in Tables)
            Assert.Contains(up, o => o is DropColumnOperation { Name: "Permissions_ActOnWorkItems" } d && d.Table == table);

        var down = migration.DownOperations.ToList();
        Assert.True(down[^1] is SqlOperation s && s.Sql == ActorPermissionsSimplified.DownSql);
        Assert.Equal(
            new[] { "Permissions_ActOnWorkItems", "Permissions_AnswerRuns", "Permissions_ChangeGlobalVariables" }.Order(),
            down.OfType<AddColumnOperation>().Where(o => o.Table == "ChatSessions" && o.Name != "DefaultWorkItemPermissions_Edit").Select(o => o.Name).Order());
    }
}
