using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

/// <summary>Open PR = Ask: the run parks before anything is pushed, and opens the pull request only once a person agrees.</summary>
public class PRNodeExecutorOpenPrAskTests : IDisposable
{
    private readonly string _worktree = Path.Combine(Path.GetTempPath(), "ild-pr-ask-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_worktree, recursive: true); } catch { /* best effort */ }
    }

    private PrNodeBuilder Builder(RemoteWorkItemPermissionState openPr)
    {
        Directory.CreateDirectory(_worktree);
        var b = new PrNodeBuilder();
        b.WorkItem.Permissions = new RemoteWorkItemPermissions { OpenPr = openPr };
        b.Run.WorktreePath = _worktree;
        b.Run.BaseBranchOverride = "release/1.0";
        b.Node.Config = """{"prDescriptionTemplate":"About {{WorkItem.Title}}"}""";
        var rendering = new Mock<IPromptRenderingService>();
        rendering.Setup(r => r.RenderAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<WorkItemView>(), It.IsAny<string?>()))
            .ReturnsAsync((string t, Guid _, WorkItemView _, string? _) => t.Replace("{{WorkItem.Title}}", "T"));
        b.Rendering = rendering.Object;
        b.RepositoryManager.Setup(m => m.HasUncommittedChangesAsync(_worktree)).ReturnsAsync(false);
        b.RepositoryManager.Setup(m => m.GetCommitsAheadCountAsync(_worktree, It.IsAny<string>())).ReturnsAsync(1);
        b.RepositoryManager.Setup(m => m.PushAsync(_worktree, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
            .ReturnsAsync((true, (string?)null));
        b.Remote.Setup(r => r.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new RemotePrResult(null, "https://example.com/o/r/pull/42", RemotePrStatus.Open, null));
        return b;
    }

    private static void VerifyNothingLeft(PrNodeBuilder b)
    {
        b.RepositoryManager.Verify(m => m.PushAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Never);
        b.RepositoryManager.Verify(m => m.CommitAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        b.Remote.Verify(r => r.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Ask_asks_a_person_through_a_request_naming_the_run_and_what_would_be_opened()
    {
        var b = Builder(RemoteWorkItemPermissionState.Ask);
        var requests = new Mock<IRequestService>();
        NewRequest? made = null;
        requests.Setup(r => r.CreateAsync(It.IsAny<NewRequest>(), It.IsAny<CancellationToken>()))
            .Callback<NewRequest, CancellationToken>((n, _) => made = n)
            .ReturnsAsync(new RequestCreateResult(new Request()));
        var visit = Guid.NewGuid();
        var runs = new Mock<ILoopRunStore>();
        runs.Setup(r => r.GetRunningNodeIdAsync(b.Run.Id)).ReturnsAsync(visit);
        b.Runs = runs.Object;
        b.Requests = requests.Object;

        await b.RunAsync();

        Assert.NotNull(made);
        Assert.Equal(visit, made.RunNodeId);
        Assert.Equal((RequestKinds.OpenPr, "WI-1", RequesterKinds.Run, b.Run.Id), (made.Kind, made.WorkItemId, made.RequesterKind, made.RequesterId));
        var payload = System.Text.Json.JsonDocument.Parse(made.Payload).RootElement;
        Assert.Equal(("release/1.0", "T"), (payload.GetProperty("target").GetString(), payload.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task Allow_asks_nobody()
    {
        var b = Builder(RemoteWorkItemPermissionState.Allow);
        var requests = new Mock<IRequestService>();
        b.Requests = requests.Object;

        await b.RunAsync();

        requests.Verify(r => r.CreateAsync(It.IsAny<NewRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Ask_parks_before_the_push_and_shows_what_would_be_opened()
    {
        var b = Builder(RemoteWorkItemPermissionState.Ask);
        b.Requests = new Mock<IRequestService>().Object;
        b.Runs = new Mock<ILoopRunStore>().Object;

        var outcomes = await b.RunAsync();

        VerifyNothingLeft(b);
        Assert.IsType<NodeOutcome.NodeStarting>(outcomes.First());
        var park = outcomes.OfType<NodeOutcome.WaitingAction>().Single();
        Assert.Equal(HumanFeedbackReasons.OpenPrAwaitingApproval, park.Reason);
        Assert.Equal("OnSuccess,OnFailure", park.Actions);
        Assert.Contains("**Target branch:** `release/1.0`", park.Output);
        Assert.Contains("`ild/wi-WI-1-run-", park.Output);
        Assert.Contains("**Title:** T", park.Output);
        Assert.Contains("About T", park.Output);
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.PrCreated);
    }

    [Fact]
    public async Task Approval_pushes_and_opens_the_pull_request_without_a_second_start_then_parks_for_merge()
    {
        var b = Approved("T", "About T");
        b.Run.ExternalActionResult = "go";
        b.Run.ExternalActionResultType = ExternalActionResultType.Success;

        var outcomes = await b.RunAsync();

        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.NodeStarting);
        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated { PrUrl: "https://example.com/o/r/pull/42" });
        b.RepositoryManager.Verify(m => m.PushAsync(_worktree, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Once);
        b.Remote.Verify(r => r.CreatePullRequestAsync(
            b.Repository.CloneUrl, It.IsAny<string>(), "release/1.0", "T", "About T"), Times.Once);
        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
    }

    [Fact]
    public async Task Rejection_follows_on_rejected_with_the_reason_and_pushes_nothing()
    {
        var b = Builder(RemoteWorkItemPermissionState.Ask);
        var reason = new string('r', 5000) + " Wait for the design review";
        b.Run.ExternalActionResult = reason;
        b.Run.ExternalActionResultType = ExternalActionResultType.Reject;

        var outcomes = await b.RunAsync();

        VerifyNothingLeft(b);
        var rejected = Assert.IsType<NodeOutcome.Success>(Assert.Single(outcomes));
        Assert.Equal(EdgeType.Custom, rejected.Edge);
        Assert.Equal(LoopOutputs.OnRejected, rejected.EdgeName);
        Assert.EndsWith(reason, rejected.Output);
    }

    [Theory]
    [InlineData("")]
    [InlineData(NodeSignal.RejectedByUser)]
    public async Task Rejection_without_a_reason_says_so(string signalled)
    {
        var b = Builder(RemoteWorkItemPermissionState.Ask);
        b.Run.ExternalActionResult = signalled;
        b.Run.ExternalActionResultType = ExternalActionResultType.Reject;

        var outcomes = await b.RunAsync();

        var rejected = Assert.IsType<NodeOutcome.Success>(Assert.Single(outcomes));
        Assert.Equal("A person declined to open the pull request: No reason was given.", rejected.Output);
    }

    [Fact]
    public async Task Allow_opens_the_pull_request_without_asking()
    {
        var b = Builder(RemoteWorkItemPermissionState.Allow);

        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
    }

    [Fact]
    public async Task A_second_visit_with_a_pull_request_never_asks()
    {
        var b = Builder(RemoteWorkItemPermissionState.Ask);
        b.Run.PrUrl = "https://example.com/o/r/pull/7";

        var outcomes = await b.RunAsync();

        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
        Assert.False(OpenPrAsk.Applies(b.Run, b.WorkItem));
        b.Remote.Verify(r => r.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    private const string Branch = "ild/wi-1";

    /// <summary>A run whose ask was approved as <paramref name="title"/> and <paramref name="body"/>.</summary>
    private PrNodeBuilder Approved(string title, string body, string target = "release/1.0")
    {
        var b = Builder(RemoteWorkItemPermissionState.Ask);
        b.Run.BranchName = Branch;
        var requests = new Mock<IRequestService>();
        requests.Setup(r => r.ApprovedOpenPrAsync("WI-1", b.Run.Id, b.Node.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RequestPayloads.OpenPr(b.Run.Id, Branch, target, title, body));
        b.Requests = requests.Object;
        b.Runs = new Mock<ILoopRunStore>().Object;
        return b;
    }

    [Fact]
    public async Task An_edited_title_and_description_reach_the_provider_and_the_commit_message()
    {
        var b = Approved("Edited title", "Edited **body**");
        b.Run.ExternalActionResult = string.Empty;
        b.Run.ExternalActionResultType = ExternalActionResultType.Success;
        b.RepositoryManager.Setup(m => m.HasUncommittedChangesAsync(_worktree)).ReturnsAsync(true);
        b.RepositoryManager.Setup(m => m.CommitAsync(_worktree, It.IsAny<string>())).ReturnsAsync(true);

        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        b.RepositoryManager.Verify(m => m.CommitAsync(_worktree, "Edited title"), Times.Once);
        b.Remote.Verify(r => r.CreatePullRequestAsync(b.Repository.CloneUrl, Branch, "release/1.0", "Edited title", "Edited **body**"), Times.Once);
    }

    [Fact]
    public async Task An_unedited_approval_sends_the_asked_text_although_the_work_item_changed_since()
    {
        var b = Approved("T", "About T");
        b.Run.ExternalActionResult = string.Empty;
        b.Run.ExternalActionResultType = ExternalActionResultType.Success;
        b.WorkItem.Title = "Renamed by an agent";
        b.WorkItem.Description = "Rewritten";
        var rendering = new Mock<IPromptRenderingService>(MockBehavior.Strict);
        b.Rendering = rendering.Object;

        await b.RunAsync();

        b.Remote.Verify(r => r.CreatePullRequestAsync(b.Repository.CloneUrl, Branch, "release/1.0", "T", "About T"), Times.Once);
        rendering.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_retry_of_the_step_after_the_approval_opens_what_was_approved_without_asking_again()
    {
        var b = Approved("Edited title", "Edited body");
        var requests = Mock.Get(b.Requests!);

        var outcomes = await b.RunAsync();

        Assert.IsType<NodeOutcome.NodeStarting>(outcomes.First());
        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        requests.Verify(r => r.CreateAsync(It.IsAny<NewRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        b.Remote.Verify(r => r.CreatePullRequestAsync(b.Repository.CloneUrl, Branch, "release/1.0", "Edited title", "Edited body"), Times.Once);
    }

    [Fact]
    public async Task An_approval_for_another_target_branch_is_not_used_and_the_person_is_asked_again()
    {
        var b = Approved("Edited title", "Edited body", target: "main");
        var requests = Mock.Get(b.Requests!);
        requests.Setup(r => r.CreateAsync(It.IsAny<NewRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RequestCreateResult(new Request()));

        var outcomes = await b.RunAsync();

        VerifyNothingLeft(b);
        Assert.Equal(HumanFeedbackReasons.OpenPrAwaitingApproval, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
    }

    [Fact]
    public async Task An_approved_description_over_the_providers_maximum_is_not_reused_and_the_person_is_asked_again()
    {
        var b = Approved("Edited title", new string('d', 5000));
        b.Remote.Setup(r => r.MaxPullRequestDescriptionLengthAsync(It.IsAny<string>())).ReturnsAsync(4000);
        var requests = Mock.Get(b.Requests!);
        requests.Setup(r => r.CreateAsync(It.IsAny<NewRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RequestCreateResult(new Request()));

        var outcomes = await b.RunAsync();

        VerifyNothingLeft(b);
        Assert.Equal(HumanFeedbackReasons.OpenPrAwaitingApproval, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
        requests.Verify(r => r.CreateAsync(It.Is<NewRequest>(n => n.Kind == RequestKinds.OpenPr), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_yes_with_no_approval_behind_it_asks_again_on_the_same_visit_instead_of_sending_unapproved_text()
    {
        var b = Builder(RemoteWorkItemPermissionState.Ask);
        b.Run.ExternalActionResult = "go";
        b.Run.ExternalActionResultType = ExternalActionResultType.Success;
        var requests = new Mock<IRequestService>();
        requests.Setup(r => r.CreateAsync(It.IsAny<NewRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RequestCreateResult(new Request()));
        b.Requests = requests.Object;
        b.Runs = new Mock<ILoopRunStore>().Object;

        var outcomes = await b.RunAsync();

        VerifyNothingLeft(b);
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.NodeStarting);
        Assert.Equal(HumanFeedbackReasons.OpenPrAwaitingApproval, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
        requests.Verify(r => r.CreateAsync(It.Is<NewRequest>(n => n.Kind == RequestKinds.OpenPr), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task The_approved_text_survives_a_restart_before_the_pull_request_is_opened()
    {
        using var db = new TestDb();
        var b = Builder(RemoteWorkItemPermissionState.Ask);
        b.Run.BranchName = Branch;
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        b.Node.LoopTemplateVersionId = version.Id;
        b.Node.Label = "Open PR";
        var run = new LoopRun
        {
            Id = b.Run.Id, WorkItemId = "WI-1", LoopTemplateVersionId = version.Id, Status = LoopRunStatus.WaitingHuman, CurrentNodeId = b.Node.Id,
            HumanFeedbackReason = HumanFeedbackReasons.OpenPrAwaitingApproval,
        };
        var visit = new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = run.Id, LoopNodeId = b.Node.Id, Status = LoopRunNodeStatus.WaitingHuman, StartedAt = DateTime.UtcNow };
        db.Context.AddRange(template, version, b.Node, run, visit);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manager = new Mock<IWorkItemManager>();
        manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync("WI-1", run.Id, visit.Id, "OnSuccess", string.Empty, TestActors.Human, true)).ReturnsAsync(true);
        var before = ServiceOver(db.Context, manager.Object);
        var asked = (await before.CreateAsync(new NewRequest(
            RequestKinds.OpenPr, "WI-1", $"{RequestKinds.OpenPr}:WI-1", new RequestPayloads.OpenPr(run.Id, Branch, "release/1.0", "T", "About T").ToJson(), null,
            RequesterKinds.Run, run.Id, null, RunNodeId: visit.Id), TestContext.Current.CancellationToken)).Request!;
        Assert.Equal(RequestDecisionOutcome.Approved,
            (await before.ApproveAsync(asked.Id, TestActors.Human, new OpenPrEdit("Edited title", "Edited body"), TestContext.Current.CancellationToken)).Outcome);

        // A new process: nothing of the approval is held in memory, and the work item has changed meanwhile.
        await using var afterRestart = db.Fresh();
        b.Requests = ServiceOver(afterRestart, b.WorkItems.Object);
        b.Runs = new LoopRunStore(afterRestart);
        b.WorkItem.Title = "Renamed";

        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        b.Remote.Verify(r => r.CreatePullRequestAsync(b.Repository.CloneUrl, Branch, "release/1.0", "Edited title", "Edited body"), Times.Once);
    }

    private static RequestService ServiceOver(AppDbContext context, IWorkItemManager manager)
    {
        var store = new RequestStore(context);
        return new RequestService(store, new RequestEvents(store, new Mock<IWorkItemNotifier>().Object), manager, new Mock<IIssueTracker>().Object,
            new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, new LoopRunStore(context));
    }
}
