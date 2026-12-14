using System.Reflection;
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

/// <summary>A create request approved again after its create timed out makes the one work item, not a second.</summary>
public sealed class RequestCreateOnceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly RequestStore _requests;
    private readonly RequestService _service;
    private readonly WorkItemManager _manager;

    public RequestCreateOnceTests()
    {
        _requests = new RequestStore(_db.Context);
        var events = new RequestEvents(_requests, new Mock<IWorkItemNotifier>().Object);
        _manager = new WorkItemManager(
            new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            AnswerLostAfterFirstCreate.Around(_db.ServerClient), _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared,
            issueLinks: NoIssueLinks.Instance, requests: _requests);
        _service = new RequestService(
            _requests, events, _manager, new Mock<IIssueTracker>().Object, new Mock<IGlobalVariableStore>().Object,
            new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_create_the_server_made_but_whose_answer_timed_out_is_finished_by_a_second_approve_with_the_same_item()
    {
        var dependency = (await _db.Server.Service.CreateAsync(new CreateWorkItemRequest { Title = "Dependency" }, Ct)).Id;
        var asked = (await _service.CreateAsync(new NewRequest(
            RequestKinds.CreateWorkItem, null, "create:x",
            new RequestPayloads.CreateWorkItem("Fix it", "Details", Guid.NewGuid(), null, [dependency], null, null, false, null).ToJson(),
            null, RequesterKinds.Chat, Guid.NewGuid(), null), Ct)).Request!;

        var first = await _service.ApproveAsync(asked.Id, TestActors.Human, Ct);
        var second = await _service.ApproveAsync(asked.Id, TestActors.Human, Ct);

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
        var manager = new WorkItemManager(
            new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            _db.ServerClient, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: links.Object);
        var service = new RequestService(
            _requests, new RequestEvents(_requests, new Mock<IWorkItemNotifier>().Object), manager, new Mock<IIssueTracker>().Object,
            new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
        var asked = (await service.CreateAsync(new NewRequest(
            RequestKinds.CreateWorkItem, null, "create:y",
            new RequestPayloads.CreateWorkItem("Fix it", "Details", Guid.NewGuid(), null, null, null, null, false, "https://example.com/o/r/issues/1").ToJson(),
            null, RequesterKinds.Chat, Guid.NewGuid(), null), Ct)).Request!;

        var decision = await service.ApproveAsync(asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Contains("nothing was created", decision.Error);
        Assert.Empty(await _db.Server.Service.ListAsync(null, null, Ct));
    }

    /// <summary>Lets the first create through to the server and then loses its answer, as a client timeout would.</summary>
    public class AnswerLostAfterFirstCreate : DispatchProxy
    {
        private IWorkItemServerClient _inner = null!;
        private bool _lost;

        public static IWorkItemServerClient Around(IWorkItemServerClient inner)
        {
            var proxy = Create<IWorkItemServerClient, AnswerLostAfterFirstCreate>();
            ((AnswerLostAfterFirstCreate)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(_inner, args);
            if (targetMethod.Name != nameof(IWorkItemServerClient.CreateAsync) || _lost)
                return result;
            _lost = true;
            return LoseAnswer((Task<RemoteWorkItem>)result!);
        }

        private static async Task<RemoteWorkItem> LoseAnswer(Task<RemoteWorkItem> create)
        {
            await create;
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
        }
    }
}
