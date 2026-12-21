using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

/// <summary>
/// <c>publish_pr_artifact</c> (ADR-0053): a report with images queued like a comment, its image references checked when it is queued,
/// and sent by the PR node, which hands the provider the report and the image bytes and never fails over it.
/// </summary>
public sealed class PrArtifactQueueTests : IDisposable
{
    private const string CloneUrl = "https://example.com/owner/repo.git";
    private const string PrUrl = "https://example.com/owner/repo/pull/42";
    private const string WorkItem = "WI-1";

    private static readonly Guid Png = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Pdf = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Gone = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static string Image(Guid id, string item = WorkItem) => $"![shot](/api/v1/workitems/{item}/attachments/{id})";

    private readonly TestDb _db = new();
    private readonly PrNodeBuilder _node = new(cloneUrl: CloneUrl);
    private readonly Mock<IEventLogService> _eventLog = new();
    private readonly List<(EventType Type, string Data)> _logged = [];
    private readonly ILoopRunStore _runs;
    private readonly IRequestStore _store;
    private readonly RequestService _requests;
    private readonly PrReviewService _agent;

    public PrArtifactQueueTests()
    {
        _node.Run.PrUrl = PrUrl;
        _node.Run.CurrentNodeId = _node.Node.Id;
        _node.Run.PrPushedCommit = "c19dc2d1";
        PrRunSeed.Seed(_db, prUrl: PrUrl, workItemId: WorkItem, currentNodeId: _node.Node.Id, id: _node.Run.Id);

        _node.WorkItems.Setup(w => w.ListAttachmentsAsync(WorkItem, It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new RemoteWorkItemAttachment(Png, "shot.png", "image/png", 4, DateTime.UtcNow),
            new RemoteWorkItemAttachment(Pdf, "spec.pdf", "application/pdf", 4, DateTime.UtcNow),
        });
        _node.WorkItems.Setup(w => w.GetAttachmentAsync(WorkItem, Png, It.IsAny<CancellationToken>()))
            .ReturnsAsync((new byte[] { 1, 2, 3 }, "image/png", "shot.png"));
        _eventLog.Setup(e => e.AppendAsync(It.IsAny<Guid>(), It.IsAny<EventType>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .Callback<Guid, EventType, string, Guid?, Guid?, string?>((_, type, data, _, _, _) => _logged.Add((type, data)))
            .ReturnsAsync(1);

        _runs = new LoopRunStore(_db.Fresh());
        _store = new RequestStore(_db.Fresh());
        var events = new RequestEvents(_store, new Mock<IWorkItemNotifier>().Object);
        _requests = new RequestService(
            _store, events, _node.WorkItems.Object, new Mock<IIssueTracker>().Object, new Mock<IGlobalVariableStore>().Object,
            new Mock<ILoopTemplateManager>().Object, _runs, eventLog: _eventLog.Object);
        var sessions = new Mock<IAgentSessionResolver>();
        sessions.Setup(s => s.StampAsync(It.IsAny<AgentRequester>())).ReturnsAsync(new RequestStamp(null, null, null, null, null));
        _agent = new PrReviewService(
            _runs, _node.Remote.Object, events: _eventLog.Object,
            requests: _requests, asker: new RequestAsker(_requests, sessions.Object, _runs), workItems: _node.WorkItems.Object);

        Permission(RemoteWorkItemPermissionState.Allow);
    }

    public void Dispose() => _db.Dispose();

    private Guid RunId => _node.Run.Id;

    private void Permission(RemoteWorkItemPermissionState state)
        => _node.WorkItem.Permissions = new RemoteWorkItemPermissions { PrComments = state, OpenPr = RemoteWorkItemPermissionState.Allow };

    private IReadOnlyList<PrQueuedWrite> Queue => PrCommentQueueJson.TryParse(PrRunSeed.QueueOf(_db, RunId));

    private Task<RemotePrWriteResult> PublishAsync(string name, string markdown)
        => _agent.PublishArtifactAsync(WorkItem, name, markdown, RunId);

    [Fact]
    public async Task A_report_with_an_image_of_the_runs_own_item_is_queued_as_an_artifact()
    {
        var result = await PublishAsync("New settings page", $"The page:\n{Image(Png)}");

        Assert.True(result.Ok, result.Message);
        var write = Assert.Single(Queue);
        Assert.Equal(PrQueuedWrite.Artifact, write.Kind);
        Assert.Equal("New settings page", write.TargetId);
        Assert.Contains(Png.ToString(), write.Body);
        Assert.Equal(result.Id, write.Id);
        Assert.False(write.IsHeld);
    }

    [Fact]
    public async Task A_report_with_no_images_is_accepted()
    {
        Assert.True((await PublishAsync("Benchmark", "p95 fell from 300 ms to 120 ms.")).Ok);
        Assert.Single(Queue);
    }

    [Theory]
    [InlineData("33333333-3333-3333-3333-333333333333", "WI-1", "No attachment")]
    [InlineData("11111111-1111-1111-1111-111111111111", "WI-2", "another work item")]
    [InlineData("22222222-2222-2222-2222-222222222222", "WI-1", "not an image")]
    public async Task A_missing_foreign_or_non_image_reference_is_refused_with_a_reason(string id, string item, string reason)
    {
        var result = await PublishAsync("Proof", Image(Guid.Parse(id), item));

        Assert.False(result.Ok);
        Assert.Contains(reason, result.Message);
        Assert.Empty(Queue);
    }

    [Fact]
    public async Task A_blank_name_is_refused()
    {
        var result = await PublishAsync("  ", "text");

        Assert.False(result.Ok);
        Assert.Contains("name", result.Message);
    }

    [Theory]
    [InlineData("Before/after")]
    [InlineData("Fix proof: login")]
    [InlineData("1")]
    [InlineData("-leading")]
    [InlineData("trailing.")]
    public async Task A_name_GitHub_would_refuse_is_refused_with_what_is_allowed(string name)
    {
        var result = await PublishAsync(name, "text");

        Assert.False(result.Ok);
        Assert.Contains("letters, digits, spaces", result.Message);
        Assert.Empty(Queue);
    }

    [Theory]
    [InlineData("New settings page")]
    [InlineData("v1.2_final-3")]
    [InlineData("Fix 2")]
    public async Task A_name_of_letters_digits_spaces_dots_dashes_and_underscores_is_accepted(string name)
    {
        Assert.True((await PublishAsync(name, "text")).Ok);
    }

    [Fact]
    public async Task A_report_can_be_queued_before_the_pull_request_exists_and_goes_out_when_the_pr_node_opens_it()
    {
        var early = PrRunSeed.Seed(_db, prUrl: null, workItemId: "WI-9", currentNodeId: _node.Node.Id);

        var result = await _agent.PublishArtifactAsync("WI-9", "Settings", "numbers", early.Id);

        Assert.True(result.Ok, result.Message);
        Assert.Contains("right after the PR node opens the pull request", result.Message);
        Assert.Single(PrCommentQueueJson.TryParse(PrRunSeed.QueueOf(_db, early.Id)));
        Assert.Single((await _agent.ListQueuedAsync("WI-9", early.Id, null)).Writes);
        Assert.True((await _agent.WithdrawAsync("WI-9", result.Id!, early.Id, null)).Ok);
    }

    [Fact]
    public async Task Different_names_are_different_reports_and_the_same_name_replaces_the_earlier_one()
    {
        var first = await PublishAsync("Settings", "v1");
        await PublishAsync("Benchmark", "numbers");
        var again = await PublishAsync("Settings", "v2");

        Assert.Equal(first.Id, again.Id);
        Assert.Contains("Replaced", again.Message);
        Assert.Equal(2, Queue.Count);
        Assert.Equal("v2", Queue.Single(q => q.TargetId == "Settings").Body);
    }

    [Fact]
    public async Task A_report_can_be_withdrawn_and_is_listed_until_then()
    {
        var queued = await PublishAsync("Settings", "v1");

        Assert.Equal(PrQueuedWrite.Artifact, Assert.Single((await _agent.ListQueuedAsync(WorkItem, RunId, null)).Writes).Kind);
        Assert.True((await _agent.WithdrawAsync(WorkItem, queued.Id!, RunId, null)).Ok);
        Assert.Empty(Queue);
    }

    [Fact]
    public async Task Under_ask_the_report_waits_on_a_request()
    {
        Permission(RemoteWorkItemPermissionState.Ask);

        var result = await PublishAsync("Settings", "v1");

        Assert.True(result.Ok, result.Message);
        var write = Assert.Single(Queue);
        Assert.True(write.IsHeld);
        Assert.NotEqual(PrQueuedWrite.RequestPending, write.RequestId);
    }

    private async Task<List<NodeOutcome>> DrainAsync()
    {
        _node.Runs = new LoopRunStore(_db.Fresh());
        _node.RequestStore = new RequestStore(_db.Fresh());
        _node.Requests = _requests;
        _node.Events = _eventLog.Object;
        return await _node.RunAsync();
    }

    [Fact]
    public async Task The_pr_node_hands_the_provider_the_stamped_report_the_pushed_commit_and_the_image_bytes()
    {
        string? sentMarkdown = null;
        IReadOnlyList<PrArtifactImage>? sentImages = null;
        string? sentHead = null;
        _node.Remote.Setup(r => r.PublishPullRequestArtifactAsync(CloneUrl, "42", It.IsAny<string?>(), "Settings", It.IsAny<string>(), It.IsAny<IReadOnlyList<PrArtifactImage>>()))
            .Callback<string, string, string?, string, string, IReadOnlyList<PrArtifactImage>>((_, _, head, _, md, images) => { sentHead = head; sentMarkdown = md; sentImages = images; })
            .ReturnsAsync(new RemotePrWriteResult(true, "5000000001", null));
        await PublishAsync("Settings", $"The page:\n{Image(Png)}");

        var outcomes = await DrainAsync();

        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
        Assert.Equal("c19dc2d1", sentHead);
        Assert.True(PrCommentMarker.IsStamped(sentMarkdown));
        var image = Assert.Single(sentImages!);
        Assert.Equal(new byte[] { 1, 2, 3 }, image.Content);
        Assert.Equal($"/api/v1/workitems/{WorkItem}/attachments/{Png}", image.Reference);
        Assert.Empty(Queue);
        Assert.DoesNotContain(_logged, l => l.Type == EventType.PrArtifactWarning);
        Assert.Contains("issue:5000000001", PrRunSeed.LedgerOf(_db, RunId));
    }

    [Fact]
    public async Task A_report_queued_before_the_pull_request_existed_is_sent_once_when_the_pr_node_creates_it()
    {
        var sent = 0;
        _node.Remote.Setup(r => r.CreatePullRequestAsync(CloneUrl, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new RemotePrResult(PrUrl, PrUrl, RemotePrStatus.Open, null));
        _node.Remote.Setup(r => r.PublishPullRequestArtifactAsync(CloneUrl, "42", It.IsAny<string?>(), "Settings", It.IsAny<string>(), It.IsAny<IReadOnlyList<PrArtifactImage>>()))
            .Callback(() => sent++)
            .ReturnsAsync(new RemotePrWriteResult(true, "5000000001", null));
        await PublishAsync("Settings", $"The page:\n{Image(Png)}");
        _node.Run.PrUrl = null;

        var outcomes = await DrainAsync();

        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        Assert.Equal(1, sent);
        Assert.Empty(Queue);
    }

    [Fact]
    public async Task A_warning_from_the_provider_is_recorded_on_the_run()
    {
        _node.Remote.Setup(r => r.PublishPullRequestArtifactAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<PrArtifactImage>>()))
            .ReturnsAsync(new RemotePrWriteResult(true, null, "Image shot.png was not uploaded to GitHub: refused."));
        await PublishAsync("Settings", $"The page:\n{Image(Png)}");

        await DrainAsync();

        var warning = Assert.Single(_logged, l => l.Type == EventType.PrArtifactWarning);
        Assert.Contains("Settings", warning.Data);
        Assert.Contains("was not uploaded", warning.Data);
    }

    [Fact]
    public async Task A_provider_that_throws_does_not_fail_the_pr_node_and_the_run_is_told()
    {
        _node.Remote.Setup(r => r.PublishPullRequestArtifactAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<PrArtifactImage>>()))
            .ThrowsAsync(new HttpRequestException("boom"));
        await PublishAsync("Settings", "text");

        var outcomes = await DrainAsync();

        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
        Assert.Contains(_logged, l => l.Type == EventType.PrArtifactWarning);
    }

    [Fact]
    public async Task An_absolute_image_url_that_has_left_the_work_item_is_taken_out_of_the_text_whole()
    {
        string? sentMarkdown = null;
        _node.WorkItems.Setup(w => w.GetAttachmentAsync(WorkItem, Png, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((byte[], string, string)?)null);
        _node.Remote.Setup(r => r.PublishPullRequestArtifactAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<PrArtifactImage>>()))
            .Callback<string, string, string?, string, string, IReadOnlyList<PrArtifactImage>>((_, _, _, _, md, _) => sentMarkdown = md)
            .ReturnsAsync(new RemotePrWriteResult(true, null, null));
        await PublishAsync("Settings", $"The page:\n![shot](https://ild.example/api/v1/workitems/{WorkItem}/attachments/{Png})");

        await DrainAsync();

        Assert.DoesNotContain("ild.example", sentMarkdown);
        Assert.Contains("image unavailable", sentMarkdown);
    }

    [Fact]
    public async Task An_image_that_has_left_the_work_item_is_taken_out_of_the_text_and_warned_about()
    {
        string? sentMarkdown = null;
        _node.WorkItems.Setup(w => w.GetAttachmentAsync(WorkItem, Png, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((byte[], string, string)?)null);
        _node.Remote.Setup(r => r.PublishPullRequestArtifactAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<PrArtifactImage>>()))
            .Callback<string, string, string?, string, string, IReadOnlyList<PrArtifactImage>>((_, _, _, _, md, _) => sentMarkdown = md)
            .ReturnsAsync(new RemotePrWriteResult(true, null, null));
        await PublishAsync("Settings", $"The page:\n{Image(Png)}");

        await DrainAsync();

        Assert.DoesNotContain(Png.ToString(), sentMarkdown);
        Assert.Contains("image unavailable", sentMarkdown);
        Assert.Contains(_logged, l => l.Type == EventType.PrArtifactWarning && l.Data.Contains("no longer on the work item"));
    }
}
