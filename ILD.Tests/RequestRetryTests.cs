using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using ILD.WorkItemServer.Dtos;
using Moq;

namespace ILD.Tests;

/// <summary>A request approved again after the server did its write but the answer was lost finishes with that write, done once.</summary>
public sealed class RequestRetryTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly RequestStore _requests;

    public RequestRetryTests() => _requests = new RequestStore(_db.Context);

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private RequestService Service(IWorkItemServerClient client, IIssueLinkService? links = null)
    {
        var manager = new WorkItemManager(
            new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            client, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared,
            issueLinks: links ?? NoIssueLinks.Instance, requests: _requests);
        return new RequestService(
            _requests, new RequestEvents(_requests, new Mock<IWorkItemNotifier>().Object), manager, new Mock<IIssueTracker>().Object,
            new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
    }

    private async Task<string> SeedAsync(string title)
        => (await _db.Server.Service.CreateAsync(new CreateWorkItemRequest { Title = title, Description = "" }, Ct)).Id;

    private async Task<Request> AskAsync(RequestService service, string kind, string? workItem, string payload, string? snapshot = null)
        => (await service.CreateAsync(new NewRequest(
            kind, workItem, $"{kind}:{Guid.NewGuid()}", payload, snapshot, RequesterKinds.Chat, Guid.NewGuid(), null), Ct)).Request!;

    [Fact]
    public async Task A_create_the_server_made_but_whose_answer_timed_out_is_finished_by_a_second_approve_with_the_same_item()
    {
        var service = Service(AnswerLostOnce.Around(_db.ServerClient, nameof(IWorkItemServerClient.CreateAsync)));
        var dependency = await SeedAsync("Dependency");
        var asked = await AskAsync(service, RequestKinds.CreateWorkItem, null,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", Guid.NewGuid(), null, [dependency], null, null, false, null).ToJson());

        var first = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);
        var second = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, first.Outcome);
        Assert.Contains("will not be created twice", first.Error);
        Assert.Equal(RequestDecisionOutcome.Approved, second.Outcome);
        var made = Assert.Single(await _db.Server.Service.ListAsync(null, null, Ct), w => w.Id != dependency);
        Assert.Equal($"Created work item {made.Id}", second.Request!.Outcome);
        Assert.Equal([dependency], made.Dependencies);
        Assert.Equal(RequestStates.Approved, (await _requests.GetAsync(asked.Id, Ct))!.State);
    }

    [Fact]
    public async Task A_create_that_never_reached_the_server_says_nothing_was_created()
    {
        var links = new Mock<IIssueLinkService>();
        links.Setup(l => l.ValidateNewAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("provider down", null, null));
        var service = Service(_db.ServerClient, links.Object);
        var asked = await AskAsync(service, RequestKinds.CreateWorkItem, null,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", Guid.NewGuid(), null, null, null, null, false, "https://example.com/o/r/issues/1").ToJson());

        var decision = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Contains("nothing was created", decision.Error);
        Assert.Empty(await _db.Server.Service.ListAsync(null, null, Ct));
    }

    [Fact]
    public async Task An_edit_the_server_made_but_whose_answer_timed_out_is_finished_by_a_second_approve()
    {
        var service = Service(AnswerLostOnce.Around(_db.ServerClient, nameof(IWorkItemServerClient.UpdateAsync)));
        var item = await SeedAsync("Old");
        var snapshot = new RequestPayloads.WorkItemEditSnapshot("Old", "", [], null, null, false, null, null).ToJson();
        var edit = new RequestPayloads.WorkItemEdit("New", "Why", ["b", "a"], " feature/x ", null, null, null, null, null, "clearer").ToJson();
        var asked = await AskAsync(service, RequestKinds.WorkItemEdit, item, edit, snapshot);
        var other = await AskAsync(service, RequestKinds.WorkItemEdit, item,
            new RequestPayloads.WorkItemEdit("Other", null, null, null, null, null, null, null, null, "other").ToJson(), snapshot);

        var first = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);
        var second = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, first.Outcome);
        Assert.Contains("may have been made", first.Error);
        Assert.Equal(RequestDecisionOutcome.Approved, second.Outcome);
        var stored = (await _db.Server.Service.GetAsync(item, Ct))!;
        Assert.Equal(("New", "Why", "feature/x"), (stored.Title, stored.Description, stored.BranchNameOverride));
        Assert.Equal(["b", "a"], stored.Tags);
        Assert.Equal(RequestStates.Stale, (await _requests.GetAsync(other.Id, Ct))!.State);
    }

    [Fact]
    public async Task An_edit_whose_item_someone_else_changed_to_what_it_asks_for_is_a_conflict_without_an_earlier_unanswered_write()
    {
        var service = Service(_db.ServerClient);
        var item = await SeedAsync("Old");
        var snapshot = new RequestPayloads.WorkItemEditSnapshot("Old", "", [], null, null, false, null, null).ToJson();
        var asked = await AskAsync(service, RequestKinds.WorkItemEdit, item,
            new RequestPayloads.WorkItemEdit("New", null, null, null, null, null, null, null, null, "clearer").ToJson(), snapshot);
        var other = await AskAsync(service, RequestKinds.WorkItemEdit, item,
            new RequestPayloads.WorkItemEdit("Other", null, null, null, null, null, null, null, null, "other").ToJson(), snapshot);
        await _db.Server.Service.UpdateAsync(item, new UpdateWorkItemRequest { Title = "New" }, Ct);

        var decision = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Equal(RequestStates.Pending, (await _requests.GetAsync(other.Id, Ct))!.State);
    }
}
