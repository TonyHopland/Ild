using System.Data.Common;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ILD.Tests;

public class LoopRunVariableStoreTests
{
    private static async Task<LoopRun> SeedRunAsync(TestDb db)
    {
        var lt = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        db.Context.LoopTemplates.Add(lt);
        var ltv = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = lt.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        db.Context.LoopTemplateVersions.Add(ltv);
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = Guid.NewGuid().ToString(),
            LoopTemplateVersionId = ltv.Id,
            Status = LoopRunStatus.Running,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
        };
        db.Context.LoopRuns.Add(run);
        await db.Context.SaveChangesAsync();
        return run;
    }

    [Fact]
    public async Task SetVariableAsync_creates_then_overwrites_by_name()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);

        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "first");
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "second");

        var vars = await new LoopRunStore(db.Fresh()).GetVariablesAsync(run.Id);

        var only = Assert.Single(vars);
        Assert.Equal("handoff", only.Name);
        Assert.Equal("second", only.Value);
    }

    [Fact]
    public async Task GetVariablesAsync_returns_all_variables_for_the_run_ordered_by_name()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        var store = new LoopRunStore(db.Fresh());

        await store.SetVariableAsync(run.Id, "summary", "did things");
        await store.SetVariableAsync(run.Id, "changelog", "- thing");

        var vars = await new LoopRunStore(db.Fresh()).GetVariablesAsync(run.Id);

        Assert.Equal(new[] { "changelog", "summary" }, vars.Select(v => v.Name));
    }

    [Fact]
    public async Task GetVariablesAsync_returns_empty_for_a_run_without_variables()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);

        var vars = await new LoopRunStore(db.Fresh()).GetVariablesAsync(run.Id);

        Assert.Empty(vars);
    }

    [Fact]
    public async Task GetVariablesAsync_returns_fresh_value_after_out_of_scope_update()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "summary", "stale");

        // A long-lived engine context: the first read tracks the variable row.
        var engineStore = new LoopRunStore(db.Context);
        var first = await engineStore.GetVariablesAsync(run.Id);
        Assert.Equal("stale", Assert.Single(first).Value);

        // A separate scope (mirrors the set_loop_variable MCP tool) overwrites it.
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "summary", "fresh");

        // The same engine context must observe the new value, not the tracked stale one.
        var second = await engineStore.GetVariablesAsync(run.Id);
        Assert.Equal("fresh", Assert.Single(second).Value);
    }

    [Fact]
    public async Task Variables_are_scoped_per_run()
    {
        using var db = new TestDb();
        var runA = await SeedRunAsync(db);
        var runB = await SeedRunAsync(db);
        var store = new LoopRunStore(db.Fresh());

        await store.SetVariableAsync(runA.Id, "shared", "A value");
        await store.SetVariableAsync(runB.Id, "shared", "B value");

        var aVars = await new LoopRunStore(db.Fresh()).GetVariablesAsync(runA.Id);
        Assert.Equal("A value", Assert.Single(aVars).Value);
    }


    private static async Task<Guid> SeedRunNodeAsync(TestDb db, LoopRun run, LoopRunNodeStatus status)
    {
        var node = new LoopNode
        {
            Id = Guid.NewGuid(),
            LoopTemplateVersionId = run.LoopTemplateVersionId,
            NodeType = NodeType.AI,
            Label = "ai",
        };
        db.Context.LoopNodes.Add(node);
        var runNode = new LoopRunNode
        {
            Id = Guid.NewGuid(),
            LoopRunId = run.Id,
            LoopNodeId = node.Id,
            Status = status,
            StartedAt = DateTime.UtcNow,
        };
        db.Context.LoopRunNodes.Add(runNode);
        await db.Context.SaveChangesAsync();
        return runNode.Id;
    }

    [Fact]
    public async Task Every_write_is_kept_in_the_history_after_the_variable_is_overwritten()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);

        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "first");
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "second");

        var writes = await WritesAsync(db, run.WorkItemId);

        Assert.Equal(new[] { "first", "second" }, writes.Select(w => w.Value));
    }

    [Fact]
    public async Task Each_write_records_the_value_it_replaced_and_none_when_it_created_the_variable()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);

        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "first");
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "second");

        var writes = await WritesAsync(db, run.WorkItemId);

        Assert.Equal(new string?[] { null, "first" }, writes.Select(w => w.PreviousValue));
    }

    [Fact]
    public async Task Each_write_reports_whether_it_created_the_variable_changed_it_or_left_it_as_it_was()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);

        Assert.Equal(VariableWriteEffect.Created, await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "phase", "build"));
        Assert.Equal(VariableWriteEffect.Changed, await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "phase", "review"));
        Assert.Equal(VariableWriteEffect.Unchanged, await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "phase", "review"));
        Assert.Equal(VariableWriteEffect.Changed, await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "phase", "Review"));
    }

    [Fact]
    public async Task A_write_whose_name_differs_only_in_case_overwrites_the_existing_variable()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);

        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "phase", "build");
        var effect = await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "Phase", "review");

        Assert.Equal(VariableWriteEffect.Changed, effect);
        var variable = Assert.Single(await new LoopRunStore(db.Fresh()).GetVariablesAsync(run.Id));
        Assert.Equal("review", variable.Value);
        Assert.Equal(new string?[] { null, "build" }, (await WritesAsync(db, run.WorkItemId)).Select(w => w.PreviousValue));
    }

    [Fact]
    public async Task A_variable_set_before_history_was_kept_is_recorded_as_changed_not_created()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        db.Context.LoopRunVariables.Add(new LoopRunVariable { LoopRunId = run.Id, Name = "handoff", Value = "old" });
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "new");

        var write = Assert.Single(await WritesAsync(db, run.WorkItemId));
        Assert.Equal("old", write.PreviousValue);
    }

    [Fact]
    public async Task A_database_error_on_create_is_surfaced_rather_than_retried_as_a_race()
    {
        using var db = new TestDb();

        // No such run: the insert breaks its foreign key. That is not another
        // write creating the variable first, so it must not be retried as one.
        await Assert.ThrowsAsync<DbUpdateException>(
            () => new LoopRunStore(db.Fresh()).SetVariableAsync(Guid.NewGuid(), "handoff", "value"));
    }

    private static async Task<List<LoopRunVariableWrite>> WritesAsync(TestDb db, string workItemId)
        => await db.Fresh().LoopRunVariableWrites
            .Where(w => w.LoopRun.WorkItemId == workItemId)
            .OrderBy(w => w.Id)
            .ToListAsync();

    /// <summary>Finishes whatever execution of the run is running and starts the next.</summary>
    private static async Task<Guid> NextTurnAsync(TestDb db, LoopRun run)
    {
        using (var ctx = db.Fresh())
        {
            await ctx.LoopRunNodes
                .Where(rn => rn.LoopRunId == run.Id && rn.Status == LoopRunNodeStatus.Running)
                .ExecuteUpdateAsync(s => s.SetProperty(rn => rn.Status, LoopRunNodeStatus.Succeeded));
        }
        return await SeedRunNodeAsync(db, run, LoopRunNodeStatus.Running);
    }

    [Fact]
    public async Task A_value_of_200000_characters_survives_set_read_history_and_the_turns_report()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        await NextTurnAsync(db, run);
        var big = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"line {i:D4}\n"))[..(200_000 - 1)] + "é";
        Assert.Equal(200_000, big.Length);

        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "log", big);

        Assert.Equal(big, Assert.Single(await new LoopRunStore(db.Fresh()).GetVariablesAsync(run.Id)).Value);
        Assert.Equal(big, Assert.Single(await WritesAsync(db, run.WorkItemId)).Value);
        Assert.Equal(big, Assert.Single(await new LoopRunStore(db.Fresh()).GetTurnVariableChangesForWorkItemAsync(run.WorkItemId)).Value);
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "log", big + "y");
        Assert.Equal(big, (await WritesAsync(db, run.WorkItemId)).Last().PreviousValue);
    }

    [Fact]
    public async Task A_turn_reports_the_value_it_left_and_whether_it_created_or_changed_it()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        var store = new LoopRunStore(db.Fresh());
        var first = await NextTurnAsync(db, run);
        await store.SetVariableAsync(run.Id, "summary", "draft");
        await store.SetVariableAsync(run.Id, "summary", "first pass");
        var second = await NextTurnAsync(db, run);
        await store.SetVariableAsync(run.Id, "summary", "final");

        var changes = await new LoopRunStore(db.Fresh()).GetTurnVariableChangesForWorkItemAsync(run.WorkItemId);

        var byTurn = changes.ToDictionary(c => c.RunNodeId);
        Assert.Equal(2, changes.Count);
        Assert.Equal(("first pass", true, true), (byTurn[first].Value, byTurn[first].Created, byTurn[first].ChangedLater));
        Assert.Equal(("final", false, false), (byTurn[second].Value, byTurn[second].Created, byTurn[second].ChangedLater));
    }

    [Fact]
    public async Task A_turn_that_left_a_variable_as_it_found_it_did_not_change_it()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        var store = new LoopRunStore(db.Fresh());
        await NextTurnAsync(db, run);
        await store.SetVariableAsync(run.Id, "summary", "same");
        await NextTurnAsync(db, run);
        await store.SetVariableAsync(run.Id, "summary", "temp");
        await store.SetVariableAsync(run.Id, "summary", "same");

        var changes = await new LoopRunStore(db.Fresh()).GetTurnVariableChangesForWorkItemAsync(run.WorkItemId);

        // Only the first turn, which created it; the second put it back as it was.
        Assert.True(Assert.Single(changes).Created);
    }

    [Fact]
    public async Task A_variable_set_before_history_was_kept_is_reported_as_changed()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        db.Context.LoopRunVariables.Add(new LoopRunVariable { LoopRunId = run.Id, Name = "handoff", Value = "old" });
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        await NextTurnAsync(db, run);

        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "new");

        var change = Assert.Single(await new LoopRunStore(db.Fresh()).GetTurnVariableChangesForWorkItemAsync(run.WorkItemId));
        Assert.False(change.Created);
    }

    [Fact]
    public async Task Turns_cover_every_run_of_the_work_item_and_no_other_and_runs_do_not_mix()
    {
        using var db = new TestDb();
        var first = await SeedRunAsync(db);
        var retry = await SeedRunAsync(db);
        first.Status = LoopRunStatus.Failed;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        retry.WorkItemId = first.WorkItemId;
        var other = await SeedRunAsync(db);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var store = new LoopRunStore(db.Fresh());
        var firstTurn = await NextTurnAsync(db, first);
        await store.SetVariableAsync(first.Id, "handoff", "from first");
        await NextTurnAsync(db, retry);
        await store.SetVariableAsync(retry.Id, "handoff", "from retry");
        await NextTurnAsync(db, other);
        await store.SetVariableAsync(other.Id, "handoff", "elsewhere");

        var changes = await new LoopRunStore(db.Fresh()).GetTurnVariableChangesForWorkItemAsync(first.WorkItemId);

        Assert.Equal(new[] { "from first", "from retry" }, changes.Select(c => c.Value).OrderBy(v => v));
        // The retry's write is a different run's variable, not a later change of this one.
        Assert.False(changes.Single(c => c.RunNodeId == firstTurn).ChangedLater);
    }

    [Fact]
    public async Task A_turns_value_overwritten_by_a_write_no_execution_made_is_still_changed_later()
    {
        // The turn's pill shows the value it left; once anything has overwritten
        // it, the pill must not read as the variable's current value.
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        var store = new LoopRunStore(db.Fresh());
        var turn = await NextTurnAsync(db, run);
        await store.SetVariableAsync(run.Id, "handoff", "a");
        using (var ctx = db.Fresh())
        {
            await ctx.LoopRunNodes.Where(rn => rn.Id == turn)
                .ExecuteUpdateAsync(s => s.SetProperty(rn => rn.Status, LoopRunNodeStatus.Succeeded), TestContext.Current.CancellationToken);
        }
        await store.SetVariableAsync(run.Id, "handoff", "b");

        var change = Assert.Single(await new LoopRunStore(db.Fresh()).GetTurnVariableChangesForWorkItemAsync(run.WorkItemId));
        Assert.Equal(("a", true), (change.Value, change.ChangedLater));
    }

    [Fact]
    public async Task A_write_no_execution_made_belongs_to_no_turn()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);

        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "value");

        Assert.Empty(await new LoopRunStore(db.Fresh()).GetTurnVariableChangesForWorkItemAsync(run.WorkItemId));
    }

    /// <summary>
    /// Commits a competing write to the variable inside the first writer's own
    /// transaction, right after that writer read the value it means to replace.
    /// </summary>
    private sealed class CompetitorAfterFirstVariableRead : DbCommandInterceptor
    {
        private int _fired;

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.Contains("\"LoopRunVariables\"", StringComparison.Ordinal)
                && !command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await using var competitor = command.Connection!.CreateCommand();
                competitor.Transaction = command.Transaction;
                competitor.CommandText = "UPDATE \"LoopRunVariables\" SET \"Value\" = 'y'";
                await competitor.ExecuteNonQueryAsync();
            }
            return result;
        }
    }

    /// <summary>
    /// The first writer's miss rolls its transaction back, taking the competitor's
    /// uncommitted update with it; the competitor then commits for real, on the
    /// connection the rollback just freed, before the first writer tries again.
    /// </summary>
    private sealed class CompetitorCommitsAfterRollback : DbTransactionInterceptor
    {
        private readonly Func<Task> _competitor;
        private int _fired;

        public CompetitorCommitsAfterRollback(Func<Task> competitor) => _competitor = competitor;

        public override async Task TransactionRolledBackAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0) await _competitor();
        }
    }

    [Fact]
    public async Task A_write_that_loses_the_variable_to_a_competitor_retries_and_records_the_value_it_replaced()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "x");

        var writerA = new LoopRunStore(new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(db.Context.Database.GetDbConnection())
            .WithPostgresSemantics()
            .AddInterceptors(
                new CompetitorAfterFirstVariableRead(),
                new CompetitorCommitsAfterRollback(() =>
                    new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "y")))
            .Options));

        await writerA.SetVariableAsync(run.Id, "handoff", "z");

        // Every write names the value it actually replaced, the competitor's included,
        // and the variable ends on the writer that retried.
        var writes = await WritesAsync(db, run.WorkItemId);
        Assert.Equal(new[] { "x", "y", "z" }, writes.Select(w => w.Value));
        Assert.Equal(new string?[] { null, "x", "y" }, writes.Select(w => w.PreviousValue));
        Assert.Equal("z", Assert.Single(await new LoopRunStore(db.Fresh()).GetVariablesAsync(run.Id)).Value);
    }

    private sealed class AppendCommittedAfterFirstVariableRead : DbCommandInterceptor
    {
        private int _fired;

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.Contains("\"LoopRunVariables\"", StringComparison.Ordinal)
                && !command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await using var competitor = command.Connection!.CreateCommand();
                competitor.Transaction = command.Transaction;
                competitor.CommandText = "UPDATE \"LoopRunVariables\" SET \"Value\" = \"Value\" || char(10) || 'from the other'";
                await competitor.ExecuteNonQueryAsync();
            }
            return result;
        }
    }

    [Fact]
    public async Task An_append_creates_the_variable_and_a_later_one_adds_a_line_after_it()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);

        var created = await new LoopRunStore(db.Fresh()).AppendVariableAsync(run.Id, "problems", "first");
        var added = await new LoopRunStore(db.Fresh()).AppendVariableAsync(run.Id, "PROBLEMS", "second");

        Assert.Equal("first".Length, created);
        Assert.Equal("first\nsecond".Length, added);
        var variable = Assert.Single(await new LoopRunStore(db.Fresh()).GetVariablesAsync(run.Id));
        Assert.Equal(("problems", "first\nsecond"), (variable.Name, variable.Value));
    }

    [Fact]
    public async Task An_append_made_while_another_lands_keeps_both()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "problems", "base");
        var writer = new LoopRunStore(new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(db.Context.Database.GetDbConnection())
            .WithPostgresSemantics()
            .AddInterceptors(new AppendCommittedAfterFirstVariableRead())
            .Options));

        var length = await writer.AppendVariableAsync(run.Id, "problems", "mine");

        const string expected = "base\nfrom the other\nmine";
        Assert.Equal(expected, Assert.Single(await new LoopRunStore(db.Fresh()).GetVariablesAsync(run.Id)).Value);
        Assert.Equal(expected.Length, length);
    }

    [Fact]
    public async Task An_append_to_an_empty_variable_adds_no_leading_newline()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "problems", "");

        var length = await new LoopRunStore(db.Fresh()).AppendVariableAsync(run.Id, "problems", "first");

        Assert.Equal("first", Assert.Single(await new LoopRunStore(db.Fresh()).GetVariablesAsync(run.Id)).Value);
        Assert.Equal(5, length);
    }

    [Fact]
    public async Task An_append_reports_the_effect_appended_and_a_create_by_append_reports_created()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);

        var effects = await new LoopRunStore(db.Fresh()).SetVariablesAsync(run.Id, [new VariableAssignment("p", "a", Append: true)]);
        var again = await new LoopRunStore(db.Fresh()).SetVariablesAsync(run.Id, [new VariableAssignment("p", "b", Append: true)]);

        Assert.Equal(VariableWriteEffect.Created, effects[0]);
        Assert.Equal(VariableWriteEffect.Appended, again[0]);
    }

    [Fact]
    public async Task An_append_stores_only_the_added_text_in_the_history_and_marks_it()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        var big = new string('x', 50_000);
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "problems", big);

        await new LoopRunStore(db.Fresh()).AppendVariableAsync(run.Id, "problems", "one more");

        var writes = await WritesAsync(db, run.WorkItemId);
        Assert.Equal(new[] { false, true }, writes.Select(w => w.IsAppend));
        Assert.Equal("one more", writes[1].Value);
        Assert.Null(writes[1].PreviousValue);
    }

    [Fact]
    public async Task A_turn_that_only_appended_reports_what_it_added()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "problems", "earlier");
        await NextTurnAsync(db, run);
        await new LoopRunStore(db.Fresh()).AppendVariableAsync(run.Id, "problems", "line a");
        await new LoopRunStore(db.Fresh()).AppendVariableAsync(run.Id, "problems", "line b");

        var change = Assert.Single(await new LoopRunStore(db.Fresh()).GetTurnVariableChangesForWorkItemAsync(run.WorkItemId));

        Assert.Equal(("line a\nline b", false, true), (change.Value, change.Created, change.Appended));
    }

    [Fact]
    public async Task A_turn_that_created_the_variable_by_appending_reports_it_created()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        await NextTurnAsync(db, run);
        await new LoopRunStore(db.Fresh()).AppendVariableAsync(run.Id, "problems", "line a");
        await new LoopRunStore(db.Fresh()).AppendVariableAsync(run.Id, "problems", "line b");

        var change = Assert.Single(await new LoopRunStore(db.Fresh()).GetTurnVariableChangesForWorkItemAsync(run.WorkItemId));

        Assert.Equal(("line a\nline b", true, false), (change.Value, change.Created, change.Appended));
    }

    [Fact]
    public async Task A_write_is_attributed_to_the_node_execution_running_when_it_landed()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        await SeedRunNodeAsync(db, run, LoopRunNodeStatus.Succeeded);
        var running = await SeedRunNodeAsync(db, run, LoopRunNodeStatus.Running);

        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "value");

        var write = Assert.Single(await WritesAsync(db, run.WorkItemId));
        Assert.Equal(running, write.RunNodeId);
    }

    [Fact]
    public async Task A_write_with_no_node_running_is_kept_unattributed()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);

        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "value");

        var write = Assert.Single(await WritesAsync(db, run.WorkItemId));
        Assert.Null(write.RunNodeId);
    }
    [Fact]
    public async Task Deleting_a_run_cascades_to_its_variables()
    {
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        await new LoopRunStore(db.Fresh()).SetVariableAsync(run.Id, "handoff", "value");

        run.Status = LoopRunStatus.Completed;
        run.CompletedAt = DateTime.UtcNow;
        await new LoopRunStore(db.Fresh()).UpdateRunAsync(run);

        var deleted = await new LoopRunStore(db.Fresh()).DeleteAsync(run.Id);
        Assert.True(deleted);

        using var verify = db.Fresh();
        Assert.Equal(0, await verify.LoopRunVariables.Where(v => v.LoopRunId == run.Id).CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await verify.LoopRunVariableWrites.Where(w => w.LoopRunId == run.Id).CountAsync(TestContext.Current.CancellationToken));
    }
}
