using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Tests.WorkItemServer;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using ILD.WorkItemServer.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using WorkItemStatus = ILD.WorkItemServer.Domain.WorkItemStatus;

namespace ILD.Tests.Integration;

/// <summary>Two ILDs, each with a database and a data folder of its own, on one real WorkItem server (ADR-0059).</summary>
public sealed class TwoIldsOneBoardTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WorkItemServerFactory _board = WorkItemServerFactory.ForParallelCalls("test-key");
    private readonly Ild _laptop;
    private readonly Ild _gamingPc;

    public TwoIldsOneBoardTests()
    {
        _laptop = new Ild("Laptop", _board);
        _gamingPc = new Ild("Gaming PC", _board);
    }

    public async ValueTask InitializeAsync()
    {
        await _laptop.AddRepositoryAsync();
        await _gamingPc.AddRepositoryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _laptop.DisposeAsync();
        await _gamingPc.DisposeAsync();
        await _board.DisposeAsync();
    }

    [Fact]
    public async Task An_item_is_one_ilds_until_it_stops_answering_and_its_run_ends_when_the_other_took_it()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        await _laptop.SchedulerPassAsync();
        await _gamingPc.SchedulerPassAsync();
        Assert.Equal(1, (await _laptop.RunOfAsync(id))!.ClaimNumber);
        Assert.Null(await _gamingPc.RunOfAsync(id));

        var person = await _gamingPc.Factory.CreateAuthenticatedClientAsync();
        var refused = await person.PutAsJsonAsync($"/api/v1/workitems/{id}", new { title = "Mine", description = "" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("Laptop", (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("claimedBy").GetString());

        await LapseAsync(id);
        await _laptop.SettleAsync();
        Assert.Equal(("Laptop", 1L, WorkItemStatus.Running), await ClaimAsync(id));

        await LapseAsync(id);
        await _gamingPc.SchedulerPassAsync();
        await _laptop.SettleAsync();
        Assert.Equal(("Gaming PC", 2L, WorkItemStatus.Running), await ClaimAsync(id));
        var lost = await _laptop.RunOfAsync(id);
        Assert.Equal((LoopRunStatus.Cancelled, "Claimed by Gaming PC"), (lost!.Status, lost.HumanFeedbackReason));
    }

    [Fact]
    public async Task A_run_from_before_claims_keeps_its_item_after_the_upgrade()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        using (var old = _board.AuthedClient())
            (await old.PostAsJsonAsync($"/workitems/{id}/transition", new { targetStatus = (int)WorkItemStatus.Running }, Ct)).EnsureSuccessStatusCode();
        await _laptop.AddRunAsync(id, claimNumber: null);

        await _laptop.SettleAsync();

        Assert.Equal(("Laptop", 0L, WorkItemStatus.Running), await ClaimAsync(id));
        Assert.Equal(LoopRunStatus.Running, (await _laptop.RunOfAsync(id))!.Status);
    }

    [Fact]
    public async Task An_item_whose_branch_another_ild_works_on_stays_ready_and_says_so()
    {
        var first = await NewItemAsync(WorkItemStatus.Ready, branch: "feature/x");
        await _laptop.SchedulerPassAsync();
        var second = await NewItemAsync(WorkItemStatus.Ready, branch: "feature/x");
        var reason = $"The branch feature/x is in use by #{first}";
        var person = await _gamingPc.Factory.CreateAuthenticatedClientAsync();
        async Task<JsonElement> HoldAsync() => (await person.GetFromJsonAsync<JsonElement>($"/api/v1/workitems/{second}", Ct)).GetProperty("branchHold");

        await _gamingPc.SchedulerPassAsync();
        Assert.Equal(reason, (await HoldAsync()).GetProperty("reason").GetString());
        var refused = await person.PostAsJsonAsync($"/api/v1/workitems/{second}/start", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(reason, (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("error").GetString());

        using (var board = _board.AuthedClient())
            (await board.PutAsJsonAsync($"/workitems/{second}", new { branchNameOverride = "feature/y" }, Ct)).EnsureSuccessStatusCode();
        await _gamingPc.SchedulerPassAsync();
        Assert.Equal(JsonValueKind.Null, (await HoldAsync()).ValueKind);
        Assert.Equal(1, (await _gamingPc.RunOfAsync(second))!.ClaimNumber);
    }

    [Fact]
    public async Task A_branch_a_run_was_renamed_to_is_its_own_on_the_whole_board()
    {
        var first = await NewItemAsync(WorkItemStatus.Ready, branch: "feature/x");
        await _laptop.SchedulerPassAsync();
        await _laptop.SetBranchAsync(first, "feature/renamed");
        await _laptop.SettleAsync();
        var second = await NewItemAsync(WorkItemStatus.Ready, branch: "feature/x");
        await _gamingPc.SchedulerPassAsync();
        Assert.NotNull(await _gamingPc.RunOfAsync(second));

        var person = await _gamingPc.Factory.CreateAuthenticatedClientAsync();
        var refused = await person.PutAsJsonAsync($"/api/v1/workitems/{second}", new { title = "x", description = "", branchNameOverride = "feature/renamed" }, Ct);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal($"The branch feature/renamed is in use by #{first}", (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_run_gets_a_new_branch_only_when_no_other_ild_works_on_it_and_none_takes_it_while_git_renames()
    {
        var first = await NewItemAsync(WorkItemStatus.Ready);
        await _laptop.SchedulerPassAsync();
        var second = await NewItemAsync(WorkItemStatus.Ready, branch: "feature/z");
        await _gamingPc.SchedulerPassAsync();
        Assert.Equal("Gaming PC", (await ClaimAsync(second)).Holder);

        var refused = await _laptop.RenameAsync(first, "feature/z", () => throw new InvalidOperationException("renamed"));
        var third = await NewItemAsync(WorkItemStatus.Ready, branch: "feature/free");
        var renamed = await _laptop.RenameAsync(first, "feature/free", async () =>
        {
            await _gamingPc.SchedulerPassAsync();
            return true;
        });

        Assert.Equal((new ClaimCheck.Held(BranchInUse: true), new ClaimCheck.Held()), (refused, renamed));
        Assert.Equal((null, WorkItemStatus.Ready), ((await ClaimAsync(third)).Holder, (await ClaimAsync(third)).Status));
    }

    [Fact]
    public async Task After_the_board_was_restored_from_before_the_claim_an_ild_takes_its_item_back_under_its_number()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        await _laptop.SchedulerPassAsync();
        await RestoreFromBeforeTheClaimAsync(id);

        await _laptop.SettleAsync();

        Assert.Equal(("Laptop", 1L, WorkItemStatus.Running), await ClaimAsync(id));
        Assert.Equal(LoopRunStatus.Running, (await _laptop.RunOfAsync(id))!.Status);
    }

    [Fact]
    public async Task An_item_another_ild_had_after_the_restore_is_not_taken_back()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        await using (var db = _board.NewDbContext())
            await db.WorkItems.Where(w => w.Id == id).ExecuteUpdateAsync(s => s.SetProperty(w => w.ClaimNumber, 2), Ct);
        await _laptop.SchedulerPassAsync();
        await RestoreFromBeforeTheClaimAsync(id);
        await _gamingPc.SchedulerPassAsync();
        await _gamingPc.ParkAsync(id, "The build failed", release: true);

        await _laptop.SettleAsync();

        var run = (await _laptop.RunOfAsync(id))!;
        Assert.Equal((3L, LoopRunStatus.Cancelled, WorkItemClaims.MovedOn), (run.ClaimNumber, run.Status, run.HumanFeedbackReason));
        Assert.Equal((null, 1L, WorkItemStatus.HumanFeedback), await ClaimAsync(id));
    }

    [Fact]
    public async Task A_run_that_finishes_right_after_a_restore_gets_its_item_done()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        await _laptop.SchedulerPassAsync();
        await RestoreFromBeforeTheClaimAsync(id);

        Assert.True(await _laptop.FinishAsync(id, "https://example.com/owner/repo/pull/12"));

        Assert.Equal((null, 1L, WorkItemStatus.Done), await ClaimAsync(id));
    }

    [Fact]
    public async Task An_item_another_ild_holds_shows_only_what_the_server_says_and_nothing_here_changes_it()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        await _gamingPc.AddRunAsync(id, claimNumber: 0, LoopRunStatus.Failed);
        var old = (await _gamingPc.RunOfAsync(id))!.Id;
        var request = await _gamingPc.AddRequestAsync(id);
        await _laptop.SchedulerPassAsync();
        await _laptop.ParkAsync(id, "Which colour?");
        var person = await _gamingPc.Factory.CreateAuthenticatedClientAsync();
        async Task<JsonElement> GetAsync(string path) => await person.GetFromJsonAsync<JsonElement>($"/api/v1/{path}", Ct);
        async Task RefusedAsync(HttpMethod method, string path)
        {
            var refused = await person.SendAsync(new HttpRequestMessage(method, $"/api/v1/{path}") { Content = JsonContent.Create(new { }) }, Ct);
            var body = await refused.Content.ReadAsStringAsync(Ct);
            Assert.True(refused.StatusCode == HttpStatusCode.Conflict, $"{method} {path}: {refused.StatusCode} {body}");
            Assert.Equal("""{"error":"Claimed by Laptop","claimedBy":"Laptop"}""", body);
        }

        var item = await GetAsync($"workitems/{id}");
        var claim = item.GetProperty("claim");
        Assert.Equal(("Laptop", false, JsonValueKind.Null),
            (claim.GetProperty("holder").GetProperty("name").GetString(), claim.GetProperty("isMine").GetBoolean(), claim.GetProperty("lapsed").ValueKind));
        Assert.Equal("Which colour?", item.GetProperty("statusReason").GetString());
        AssertNothingOfRunsHere(item);
        Assert.Equal(0, item.GetProperty("pendingRequestCount").GetInt32());
        Assert.Equal(claim.GetRawText(), (await GetAsync($"agent/workitems/{id}")).GetProperty("claim").GetRawText());
        Assert.Equal(claim.GetRawText(), (await GetAsync("agent/workitems"))[0].GetProperty("claim").GetRawText());
        Assert.Equal(claim.GetRawText(), (await GetAsync("workitems/page?status=HumanFeedback&brief=true")).GetProperty("items")[0].GetProperty("claim").GetRawText());
        Assert.Equal(1, (await GetAsync("workitems/counts")).GetProperty("waitingElsewhere").GetInt32());
        Assert.Equal(0, (await GetAsync("requests?state=pending&brief=true")).GetArrayLength());

        await RefusedAsync(HttpMethod.Post, $"workitems/{id}/cleanup-to-done");
        await RefusedAsync(HttpMethod.Post, $"agent/workitems/{id}/queue");
        await RefusedAsync(HttpMethod.Post, $"loopruns/{old}/nodes/{Guid.NewGuid()}/retry");
        await RefusedAsync(HttpMethod.Post, $"requests/{request}/approve");
        Assert.Equal(RequestStates.Pending, (await GetAsync($"requests/{request}")).GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.OK, (await person.PutAsJsonAsync($"/api/v1/loopruns/{old}/retain", new { retain = true }, Ct)).StatusCode);

        await LapseAsync(id);
        item = await GetAsync($"workitems/{id}");
        Assert.Equal(("Laptop", false), (item.GetProperty("claim").GetProperty("lapsed").GetProperty("name").GetString(), item.GetProperty("claim").GetProperty("lapsed").GetProperty("wasMine").GetBoolean()));
        AssertNothingOfRunsHere(item);
        Assert.Equal(0, (await GetAsync("workitems/counts")).GetProperty("waitingElsewhere").GetInt32());
        Assert.Equal((1, 1), (item.GetProperty("pendingRequestCount").GetInt32(), (await GetAsync("requests?state=pending&brief=true")).GetArrayLength()));
        var approved = await person.PostAsJsonAsync($"/api/v1/requests/{request}/approve", new { }, Ct);
        Assert.True(approved.IsSuccessStatusCode, await approved.Content.ReadAsStringAsync(Ct));
        Assert.Equal(WorkItemStatus.Ready, (await ClaimAsync(id)).Status);
    }

    private static void AssertNothingOfRunsHere(JsonElement item)
    {
        foreach (var field in new[] { "currentLoopRunId", "latestLoopRunId", "worktreePath", "branchName", "humanFeedbackReason", "humanFeedbackActions", "prStatus", "prUrl", "startedAt" })
            Assert.True(item.GetProperty(field).ValueKind == JsonValueKind.Null, $"{field} is {item.GetProperty(field)}");
    }

    [Fact]
    public async Task A_run_that_lost_its_item_says_nothing_of_it_once_the_other_ild_finished_it()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        await _laptop.SchedulerPassAsync();
        await LapseAsync(id);
        await _gamingPc.SchedulerPassAsync();
        await _laptop.SettleAsync();
        var other = await _gamingPc.Factory.CreateAuthenticatedClientAsync();
        var done = await other.PostAsync($"/api/v1/workitems/{id}/cleanup-to-done", null, Ct);
        Assert.True(done.IsSuccessStatusCode, await done.Content.ReadAsStringAsync(Ct));
        var dependent = await NewItemAsync(WorkItemStatus.Backlog, dependsOn: id);

        var person = await _laptop.Factory.CreateAuthenticatedClientAsync();
        var item = await person.GetFromJsonAsync<JsonElement>($"/api/v1/workitems/{id}", Ct);
        var dependencies = await person.GetFromJsonAsync<JsonElement>($"/api/v1/workitems/{dependent}/dependencies", Ct);

        Assert.Equal((null, 2L, WorkItemStatus.Done), await ClaimAsync(id));
        AssertNothingOfRunsHere(item);
        AssertNothingOfRunsHere(dependencies[0]);
        Assert.Equal(LoopRunStatus.Cancelled, (await _laptop.RunOfAsync(id))!.Status);
    }

    [Fact]
    public async Task With_one_ild_a_finished_run_still_shows_on_an_item_a_person_moved_on()
    {
        await using var board = WorkItemServerFactory.ForParallelCalls("test-key");
        await using var only = new Ild("Laptop", board);
        await only.AddRepositoryAsync();
        var id = await NewItemAsync(WorkItemStatus.Ready, board: board);
        await only.SchedulerPassAsync();
        await only.ParkAsync(id, "NodeFailed", release: true);
        var person = await only.Factory.CreateAuthenticatedClientAsync();
        var done = await person.PostAsync($"/api/v1/workitems/{id}/cleanup-to-done", null, Ct);
        Assert.True(done.IsSuccessStatusCode, await done.Content.ReadAsStringAsync(Ct));

        var item = await person.GetFromJsonAsync<JsonElement>($"/api/v1/workitems/{id}", Ct);

        Assert.Equal((null, 2L, WorkItemStatus.Done), await ClaimAsync(id, board));
        Assert.Equal((await only.RunOfAsync(id))!.Id, item.GetProperty("currentLoopRunId").GetGuid());
    }

    [Fact]
    public async Task What_another_ilds_run_left_waiting_is_not_told_as_an_old_run_here_saw_it()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        await _gamingPc.AddRunAsync(id, claimNumber: 0, LoopRunStatus.Failed);
        await _laptop.SchedulerPassAsync();
        await _laptop.ParkAsync(id, "NodeFailed", release: true);

        var person = await _gamingPc.Factory.CreateAuthenticatedClientAsync();
        var item = await person.GetFromJsonAsync<JsonElement>($"/api/v1/workitems/{id}", Ct);

        Assert.Equal(JsonValueKind.Null, item.GetProperty("claim").GetProperty("holder").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("currentLoopRunId").ValueKind);
        Assert.Equal("NodeFailed", item.GetProperty("statusReason").GetString());

        var other = await _laptop.Factory.CreateAuthenticatedClientAsync();
        var done = await other.PostAsync($"/api/v1/workitems/{id}/cleanup-to-done", null, Ct);
        Assert.True(done.IsSuccessStatusCode, await done.Content.ReadAsStringAsync(Ct));
        AssertNothingOfRunsHere(await person.GetFromJsonAsync<JsonElement>($"/api/v1/workitems/{id}", Ct));
    }

    [Fact]
    public async Task Cleaning_up_asks_first_and_can_be_repeated_when_the_server_goes_away_after_the_run_was_stopped()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        await _laptop.SchedulerPassAsync();
        var person = await _laptop.Factory.CreateAuthenticatedClientAsync();
        async Task<(HttpStatusCode, string?)> CleanUpAsync()
        {
            var answer = await person.PostAsync($"/api/v1/workitems/{id}/cleanup-to-done", null, Ct);
            var body = await answer.Content.ReadAsStringAsync(Ct);
            return (answer.StatusCode, body.Length == 0 ? null : JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
        }

        _laptop.Unreachable = _ => true;
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "The WorkItem Server did not answer. Nothing was changed."), await CleanUpAsync());
        Assert.Equal(LoopRunStatus.Running, (await _laptop.RunOfAsync(id))!.Status);

        _laptop.Unreachable = path => path.EndsWith("/transition", StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "The run was stopped, but the WorkItem Server did not answer, so the work item was not moved. Try again."), await CleanUpAsync());
        Assert.Equal(LoopRunStatus.Cancelled, (await _laptop.RunOfAsync(id))!.Status);

        _laptop.Unreachable = _ => false;
        Assert.Equal((HttpStatusCode.OK, null), await CleanUpAsync());
        Assert.Equal((null, 1L, WorkItemStatus.Done), await ClaimAsync(id));
    }

    [Fact]
    public async Task Deleting_the_run_an_item_waits_with_gives_the_item_up()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        await _laptop.SchedulerPassAsync();
        await _laptop.ParkAsync(id, "Which colour?");
        var person = await _laptop.Factory.CreateAuthenticatedClientAsync();

        var deleted = await person.DeleteAsync($"/api/v1/loopruns/{(await _laptop.RunOfAsync(id))!.Id}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal((null, 1L, WorkItemStatus.HumanFeedback), await ClaimAsync(id));
    }

    private async Task<string> NewItemAsync(
        WorkItemStatus status, string? branch = null, string? dependsOn = null, WorkItemServerFactory? board = null)
    {
        using var client = (board ?? _board).AuthedClient();
        var created = await client.PostAsJsonAsync("/workitems", new CreateWorkItemRequest
        {
            Title = "x", ForceStatus = status, BranchNameOverride = branch, Dependencies = dependsOn is null ? null : [dependsOn],
            Ild = new IldBlockDto { Version = 4, RepositoryAddress = Ild.RepositoryAddress, LoopName = EveryItemHasALoop.Loop.Name },
        }, Ct);
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
    }

    private async Task<(string? Holder, long Number, WorkItemStatus Status)> ClaimAsync(string id, WorkItemServerFactory? board = null)
    {
        await using var db = (board ?? _board).NewDbContext();
        var item = await db.WorkItems.SingleAsync(w => w.Id == id, Ct);
        return ((await db.Instances.SingleOrDefaultAsync(i => i.Id == item.ClaimInstanceId, Ct))?.Name, item.ClaimNumber, item.Status);
    }

    private async Task RestoreFromBeforeTheClaimAsync(string id)
    {
        await using var db = _board.NewDbContext();
        await db.WorkItemHistoryEntries.Where(e => e.WorkItemId == id && e.Kind != WorkItemHistoryKind.Created).ExecuteDeleteAsync(Ct);
        await db.WorkItemHistoryEntries.Where(e => e.WorkItemId == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Timestamp, DateTime.UtcNow.AddHours(-1)), Ct);
        await db.WorkItems.Where(w => w.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(w => w.Status, WorkItemStatus.Ready).SetProperty(w => w.ClaimInstanceId, (Guid?)null)
            .SetProperty(w => w.ClaimNumber, 0).SetProperty(w => w.LastHeartbeatAt, (DateTime?)null), Ct);
    }

    private async Task LapseAsync(string id)
    {
        await using var db = _board.NewDbContext();
        await db.WorkItems.Where(w => w.Id == id).ExecuteUpdateAsync(s => s.SetProperty(w => w.LastHeartbeatAt, DateTime.UtcNow.AddMinutes(-16)), Ct);
        Assert.Equal(1, await new WorkItemService(db, TimeProvider.System).SweepAsync(db, DateTime.UtcNow, Ct));
    }

    private sealed class Ild : IAsyncDisposable
    {
        public const string RepositoryAddress = "example.com/owner/repo";

        public ApiFactory Factory { get; }

        /// <summary>The paths of the WorkItem server that this ILD gets no answer from.</summary>
        public Func<string, bool> Unreachable { get; set; } = _ => false;

        public Ild(string name, WorkItemServerFactory board)
        {
            var engine = new Mock<ILoopEngine>();
            engine.Setup(e => e.GetActiveRunIdsAsync()).ReturnsAsync([]);
            engine.Setup(e => e.StartRunAsync(It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
                .Returns((string id, long? number, CancellationToken _) => AddRunAsync(id, number));
            engine.Setup(e => e.EndLostRunAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<RemoteWorkItemStatus?>()))
                .Returns(async (Guid runId, string reason, RemoteWorkItemStatus? _) => await InDatabaseAsync(async db =>
                {
                    var run = await db.LoopRuns.SingleAsync(r => r.Id == runId, Ct);
                    (run.Status, run.HumanFeedbackReason) = (LoopRunStatus.Cancelled, reason);
                    return await db.SaveChangesAsync(Ct);
                }));
            Factory = new ApiFactory(
                new Dictionary<string, string?> { [InstanceIdentity.NameVariable] = name },
                services =>
                {
                    services.ReplaceSingleton(engine.Object);
                    services.ReplaceSingleton<ILocalNameBook>(new EveryItemHasALoop());
                    services.RemoveAll<IWorkItemServerClient>();
                    services.AddHttpClient<IWorkItemServerClient, WorkItemServerClient>()
                        .ConfigurePrimaryHttpMessageHandler(() => new Line(this) { InnerHandler = board.Server.CreateHandler() });
                });
        }

        private sealed class Line(Ild ild) : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                => ild.Unreachable(request.RequestUri!.AbsolutePath) ? throw new HttpRequestException("no route") : base.SendAsync(request, ct);
        }

        /// <summary>A chat asks to queue the item.</summary>
        public Task<Guid> AddRequestAsync(string workItemId) => InDatabaseAsync(async db =>
        {
            var request = new Request
            {
                Id = Guid.NewGuid(), Kind = RequestKinds.ControlRun, WorkItemId = workItemId,
                TargetKey = RequestTargets.ControlRun(workItemId, RequestPayloads.ControlRunActions.Queue),
                Payload = new RequestPayloads.ControlRun(RequestPayloads.ControlRunActions.Queue, null, null, null).ToJson(),
                State = RequestStates.Pending, RequesterKind = RequesterKinds.Chat, RequesterId = Guid.NewGuid(), RequesterDetail = "a chat", CreatedAt = DateTime.UtcNow,
            };
            db.Add(request);
            await db.SaveChangesAsync(Ct);
            return request.Id;
        });

        /// <summary>The item's run here stops for a person, or ends when it gives the item up.</summary>
        public async Task ParkAsync(string workItemId, string reason, bool release = false)
        {
            using var scope = Factory.Services.CreateScope();
            var moved = await scope.ServiceProvider.GetRequiredService<IWorkItemServerClient>().TransitionAsync(await OptionsAsync(scope), workItemId,
                new RemoteTransitionRequest { TargetStatus = RemoteWorkItemStatus.HumanFeedback, Reason = reason, Release = release }, ILD.Core.Services.Remote.WorkItemActor.System("test", "test"), Ct);
            Assert.True(moved.Success, moved.Reason);
            await InDatabaseAsync(db => db.LoopRuns.Where(r => r.WorkItemId == workItemId).ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, release ? LoopRunStatus.Failed : LoopRunStatus.WaitingHuman), Ct));
        }

        /// <summary>The item's run here merges its pull request and moves the item to Done.</summary>
        public async Task<bool> FinishAsync(string workItemId, string pullRequest)
        {
            var run = (await RunOfAsync(workItemId))!;
            using var scope = Factory.Services.CreateScope();
            var workItems = scope.ServiceProvider.GetRequiredService<IWorkItemManager>();
            var actor = ILD.Core.Services.Remote.WorkItemActor.System("test", "test");
            await workItems.RecordPullRequestAsync(actor, workItemId, pullRequest, run.Id, merged: true);
            return await workItems.TransitionAsync(actor, workItemId, RemoteWorkItemStatus.Done, currentLoopRunId: run.Id);
        }

        public Task AddRepositoryAsync() => InDatabaseAsync(async db =>
        {
            var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "p", Type = "forgejo", Url = "https://example.com" };
            db.AddRange(provider, new Repository { Id = Guid.NewGuid(), Name = "r", CloneUrl = $"https://{RepositoryAddress}.git", RemoteProviderId = provider.Id });
            return await db.SaveChangesAsync(Ct);
        });

        public async Task SchedulerPassAsync()
        {
            using var scope = Factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IRemoteWorkItemCoordinator>()
                .RunPollCycleAsync(await OptionsAsync(scope), maxConcurrent: 10, claimReadyItems: true, Ct);
        }

        public async Task SettleAsync()
        {
            using var scope = Factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IWorkItemClaims>().SettleAllAsync(await OptionsAsync(scope), Ct);
        }

        public Task AddRunAsync(string workItemId, long? claimNumber, LoopRunStatus status = LoopRunStatus.Running) => InDatabaseAsync(async db =>
        {
            var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"t-{Guid.NewGuid():N}" };
            var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
            var node = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, Label = "ai", NodeType = NodeType.AI };
            var run = new LoopRun
            {
                Id = Guid.NewGuid(), WorkItemId = workItemId, LoopTemplateVersionId = version.Id, Status = status,
                StartedAt = DateTime.UtcNow, ClaimNumber = claimNumber,
            };
            db.AddRange(template, version, node, run,
                new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = run.Id, LoopNodeId = node.Id, Status = LoopRunNodeStatus.Running, StartedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });

        public async Task<ClaimCheck> RenameAsync(string workItemId, string branch, Func<Task<bool>> rename)
            => await Factory.Services.GetRequiredService<IWorkItemClaims>().RenameBranchAsync((await RunOfAsync(workItemId))!, branch, rename, Ct);

        public Task SetBranchAsync(string workItemId, string branch)
            => InDatabaseAsync(db => db.LoopRuns.Where(r => r.WorkItemId == workItemId).ExecuteUpdateAsync(s => s.SetProperty(r => r.BranchName, branch), Ct));

        public Task<LoopRun?> RunOfAsync(string workItemId)
            => InDatabaseAsync(db => db.LoopRuns.AsNoTracking().SingleOrDefaultAsync(r => r.WorkItemId == workItemId, Ct));

        private async Task<T> InDatabaseAsync<T>(Func<AppDbContext, Task<T>> work)
        {
            using var scope = Factory.Services.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }

        private static Task<WorkItemServerOptions> OptionsAsync(IServiceScope scope)
            => scope.ServiceProvider.GetRequiredService<IWorkItemServerOptionsResolver>().ResolveForRepositoryAsync(null, Ct);

        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }
}
