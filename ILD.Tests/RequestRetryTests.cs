using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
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

    private RequestService Service(IWorkItemServerClient client, IIssueLinkService? links = null, IWorkItemNotifier? notifier = null)
    {
        var manager = new WorkItemManagerBuilder(_db)
        {
            Server = client,
            IssueLinks = links ?? NoIssueLinks.Instance,
            Requests = _requests,
            Notifier = notifier,
        }.Build();
        return new RequestService(
            _requests, new RequestEvents(_requests, new Mock<IWorkItemNotifier>().Object), manager, new Mock<IIssueTracker>().Object,
            new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
    }

    private async Task<string> SeedAsync(string title)
        => (await _db.Server.Service.CreateAsync(new CreateWorkItemRequest { Title = title, Description = "" }, Ct)).Id;

    private Guid SeedRepository()
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example.com" };
        var repository = new Repository { Id = Guid.NewGuid(), Name = "repo", CloneUrl = "https://example.com/owner/repo.git", RemoteProviderId = provider.Id };
        _db.Context.RemoteProviders.Add(provider);
        _db.Context.Repositories.Add(repository);
        _db.Context.SaveChanges();
        return repository.Id;
    }

    private async Task<Request> AskAsync(RequestService service, string kind, string? workItem, string payload, string? snapshot = null)
        => (await service.CreateAsync(new NewRequest(
            kind, workItem, $"{kind}:{Guid.NewGuid()}", payload, snapshot, RequesterKinds.Chat, Guid.NewGuid(), null), Ct)).Request!;

    [Fact]
    public async Task A_create_the_server_made_but_whose_answer_timed_out_is_finished_by_a_second_approve_with_the_same_item()
    {
        var service = Service(AnswerLostOnce.Around(_db.ServerClient, nameof(IWorkItemServerClient.CreateAsync)));
        var dependency = await SeedAsync("Dependency");
        var asked = await AskAsync(service, RequestKinds.CreateWorkItem, null,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", SeedRepository(), null, [dependency], null, null, null).ToJson());

        var first = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);
        var second = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, first.Outcome);
        Assert.Contains("Approve again to finish", first.Error);
        Assert.Equal(RequestDecisionOutcome.Approved, second.Outcome);
        var made = Assert.Single(await _db.Server.Service.ListAsync(null, null, Ct), w => w.Id != dependency);
        Assert.Equal($"Created work item {made.Id}", second.Request!.Outcome);
        Assert.Equal([dependency], made.Dependencies);
        Assert.Equal(RequestStates.Approved, (await _requests.GetAsync(asked.Id, Ct))!.State);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.BadRequest, true)]
    [InlineData(System.Net.HttpStatusCode.Unauthorized, true)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests, false)]
    public async Task A_create_the_server_refused_is_reported_as_a_refusal_not_as_one_that_may_have_been_made(
        System.Net.HttpStatusCode status, bool refused)
    {
        var service = Service(AnswerLostOnce.Around(_db.ServerClient, nameof(IWorkItemServerClient.CreateAsync),
            () => new HttpRequestException($"POST /workitems was refused: {(int)status}.", null, status), reaches: false));
        var asked = await AskAsync(service, RequestKinds.CreateWorkItem, null,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", SeedRepository(), null, null, null, null, null).ToJson());

        var first = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, first.Outcome);
        if (refused)
        {
            Assert.Contains("refused to create the work item", first.Error);
            Assert.DoesNotContain("may have been created", first.Error);
            Assert.Null((await _requests.GetAsync(asked.Id, Ct))!.WriteUnansweredAt);
        }
        else
            Assert.Contains("may have been created", first.Error);
        Assert.Empty(await _db.Server.Service.ListAsync(null, null, Ct));

        var second = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);
        Assert.Equal(RequestDecisionOutcome.Approved, second.Outcome);
    }

    private const string Issue = "https://github.com/o/tracker/issues/12";

    /// <summary>A repository on GitHub and the real link checks over <paramref name="http"/>, as the app wires them.</summary>
    private (Guid Repository, IIssueLinkService Links) IssueLinks(RoutingHttpHandler http)
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "GitHub", Type = "GitHub", Url = "https://github.com", ApiKey = "k" };
        var repository = new Repository { Id = Guid.NewGuid(), Name = "main-repo", CloneUrl = "https://github.com/o/main-repo.git", RemoteProviderId = provider.Id };
        _db.Context.RemoteProviders.Add(provider);
        _db.Context.Repositories.Add(repository);
        _db.Context.SaveChanges();
        var tracker = new IssueTracker(_db.Providers, [new GitHubRemoteGitProviderAdapter()], new HttpClient(http));
        return (repository.Id, new IssueLinkService(tracker, _requests, new RequestEvents(_requests, new Mock<IWorkItemNotifier>().Object)));
    }

    private static RoutingHttpHandler IssueProvider(Func<bool> down)
        => new RoutingHttpHandler().MapUrl(u => u.Contains("/issues/12", StringComparison.Ordinal), _ => down()
            ? throw new HttpRequestException("connection refused", null, null)
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"number":12,"state":"open"}""") });

    [Fact]
    public async Task A_create_whose_issues_provider_cannot_be_reached_stays_pending_and_says_nothing_was_created()
    {
        var (repository, links) = IssueLinks(IssueProvider(down: () => true));
        var service = Service(_db.ServerClient, links);
        var asked = await AskAsync(service, RequestKinds.CreateWorkItem, null,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", repository, null, null, null, null, Issue).ToJson());

        var decision = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Contains("nothing was created", decision.Error);
        Assert.Equal(RequestStates.Pending, (await _requests.GetAsync(asked.Id, Ct))!.State);
        Assert.Empty(await _db.Server.Service.ListAsync(null, null, Ct));
    }

    [Fact]
    public async Task A_create_made_whose_answer_was_lost_is_finished_by_a_second_approve_while_the_issues_provider_is_down()
    {
        var down = false;
        var (repository, links) = IssueLinks(IssueProvider(() => down));
        var service = Service(AnswerLostOnce.Around(_db.ServerClient, nameof(IWorkItemServerClient.CreateAsync)), links);
        var dependency = await SeedAsync("Dependency");
        var asked = await AskAsync(service, RequestKinds.CreateWorkItem, null,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", repository, null, [dependency], null, null, Issue).ToJson());

        var first = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);
        down = true;
        var second = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, first.Outcome);
        Assert.Equal(RequestDecisionOutcome.Approved, second.Outcome);
        var made = Assert.Single(await _db.Server.Service.ListAsync(null, null, Ct), w => w.Id != dependency);
        Assert.Equal(Issue, made.LinkedIssueUrl);
        Assert.Equal([dependency], made.Dependencies);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable, "nothing was created")]
    [InlineData(System.Net.HttpStatusCode.NotFound, "was not found")]
    public async Task A_create_whose_issue_link_is_not_accepted_stays_pending_and_makes_nothing(System.Net.HttpStatusCode answer, string why)
    {
        var (repository, links) = IssueLinks(new RoutingHttpHandler().MapUrl(
            u => u.Contains("/issues/12", StringComparison.Ordinal), _ => new HttpResponseMessage(answer)));
        var service = Service(_db.ServerClient, links);
        var asked = await AskAsync(service, RequestKinds.CreateWorkItem, null,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", repository, null, null, null, null, Issue).ToJson());

        var decision = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Contains(why, decision.Error);
        Assert.Equal(RequestStates.Pending, (await _requests.GetAsync(asked.Id, Ct))!.State);
        Assert.Empty(await _db.Server.Service.ListAsync(null, null, Ct));
    }

    [Fact]
    public async Task A_create_whose_unanswered_write_never_landed_is_made_on_the_retry_with_the_issue_address_the_provider_gave()
    {
        var down = false;
        var (repository, links) = IssueLinks(IssueProvider(() => down));
        var service = Service(AnswerLostOnce.Around(_db.ServerClient, nameof(IWorkItemServerClient.CreateAsync), reaches: false), links);
        var asked = await AskAsync(service, RequestKinds.CreateWorkItem, null,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", repository, null, null, null, null, $" {Issue}#issuecomment-1 ").ToJson());

        var first = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);
        down = true;
        var second = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, first.Outcome);
        Assert.Equal(RequestDecisionOutcome.Approved, second.Outcome);
        Assert.Equal(Issue, Assert.Single(await _db.Server.Service.ListAsync(null, null, Ct)).LinkedIssueUrl);
    }


    [Fact]
    public async Task An_edit_the_server_made_but_whose_answer_timed_out_is_finished_by_a_second_approve()
    {
        var service = Service(AnswerLostOnce.Around(_db.ServerClient, nameof(IWorkItemServerClient.UpdateAsync)));
        var item = await SeedAsync("Old");
        var snapshot = new RequestPayloads.WorkItemEditSnapshot("Old", "", [], null, null, null, null).ToJson();
        var edit = new RequestPayloads.WorkItemEdit("New", "Why", ["b", "a"], " feature/x ", null, null, null, null, "clearer").ToJson();
        var asked = await AskAsync(service, RequestKinds.WorkItemEdit, item, edit, snapshot);
        var other = await AskAsync(service, RequestKinds.WorkItemEdit, item,
            new RequestPayloads.WorkItemEdit("Other", null, null, null, null, null, null, null, "other").ToJson(), snapshot);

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
    public async Task An_edit_whose_write_a_proxy_answered_with_504_is_finished_by_a_second_approve_and_the_board_hears_of_it()
    {
        var notifier = new Mock<IWorkItemNotifier>();
        var service = Service(AnswerLostOnce.Around(_db.ServerClient, nameof(IWorkItemServerClient.UpdateAsync),
            () => new HttpRequestException("Gateway Timeout", null, System.Net.HttpStatusCode.GatewayTimeout)), notifier: notifier.Object);
        var item = await SeedAsync("Old");
        var snapshot = new RequestPayloads.WorkItemEditSnapshot("Old", "", [], null, null, null, null).ToJson();
        var asked = await AskAsync(service, RequestKinds.WorkItemEdit, item,
            new RequestPayloads.WorkItemEdit("New", null, null, null, null, null, null, null, "clearer").ToJson(), snapshot);

        var first = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);
        var second = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, first.Outcome);
        Assert.Contains("may have been made", first.Error);
        Assert.Equal(RequestDecisionOutcome.Approved, second.Outcome);
        notifier.Verify(n => n.WorkItemStateChangedAsync(item, It.IsAny<RemoteWorkItemStatus>(), It.IsAny<RemoteWorkItemStatus>()), Times.Once);
    }

    [Fact]
    public async Task An_edit_whose_unanswered_write_never_landed_is_a_conflict_when_someone_else_made_the_same_change()
    {
        var service = Service(AnswerLostOnce.Around(_db.ServerClient, nameof(IWorkItemServerClient.UpdateAsync), reaches: false));
        var item = await SeedAsync("Old");
        var snapshot = new RequestPayloads.WorkItemEditSnapshot("Old", "", [], null, null, null, null).ToJson();
        var asked = await AskAsync(service, RequestKinds.WorkItemEdit, item,
            new RequestPayloads.WorkItemEdit("New", null, null, null, null, null, null, null, "clearer").ToJson(), snapshot);

        var first = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);
        await _db.Server.Service.UpdateAsync(item, new UpdateWorkItemRequest { Title = "New" }, Ct);
        var second = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, first.Outcome);
        Assert.Equal(RequestDecisionOutcome.Stale, second.Outcome);
    }

    [Fact]
    public async Task An_edit_whose_item_someone_else_changed_to_what_it_asks_for_is_a_conflict_without_an_earlier_unanswered_write()
    {
        var service = Service(_db.ServerClient);
        var item = await SeedAsync("Old");
        var snapshot = new RequestPayloads.WorkItemEditSnapshot("Old", "", [], null, null, null, null).ToJson();
        var asked = await AskAsync(service, RequestKinds.WorkItemEdit, item,
            new RequestPayloads.WorkItemEdit("New", null, null, null, null, null, null, null, "clearer").ToJson(), snapshot);
        var other = await AskAsync(service, RequestKinds.WorkItemEdit, item,
            new RequestPayloads.WorkItemEdit("Other", null, null, null, null, null, null, null, "other").ToJson(), snapshot);
        await _db.Server.Service.UpdateAsync(item, new UpdateWorkItemRequest { Title = "New" }, Ct);

        var decision = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Equal(RequestStates.Pending, (await _requests.GetAsync(other.Id, Ct))!.State);
    }
}
