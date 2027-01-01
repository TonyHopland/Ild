using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Moq;

namespace ILD.Tests;

public sealed class RunDeleterTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly Mock<IRunReclaimer> _reclaimer = new();
    private readonly Mock<IRunChecks> _checks = new();
    private readonly RequestStore _requests;
    private readonly LoopRun _run;

    public RunDeleterTests()
    {
        _requests = new RequestStore(_db.Context);
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t", RecoveryPolicy = RecoveryPolicy.AutoResume };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        _run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = "WI-1", LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Completed, RecoveryPolicy = RecoveryPolicy.AutoResume,
        };
        _db.Context.LoopTemplates.Add(template);
        _db.Context.LoopTemplateVersions.Add(version);
        _db.Context.LoopRuns.Add(_run);
        _db.Context.SaveChanges();
        _reclaimer.Setup(r => r.ReclaimLocalStateAsync(_run)).ReturnsAsync(true);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private RunDeleter Deleter(ILoopRunStore? runs = null)
        => new(_reclaimer.Object, runs ?? _db.LoopRuns, _requests,
            new RequestEvents(_requests, new NoopWorkItemNotifier(), Mock.Of<IWorkItemChangeFeed>()), _checks.Object);

    private async Task<Request> SeedRequestAsync(string kind, string target, string payload = "{}")
        => (await _requests.CreateAsync(new Request
        {
            Kind = kind, WorkItemId = _run.WorkItemId, TargetKey = target, Payload = payload,
            RequesterKind = RequesterKinds.Run, RequesterId = _run.Id,
        }, Ct)).Request!;

    private async Task<string> StateOfAsync(Request request) => (await _requests.GetAsync(request.Id, Ct))!.State;

    [Fact]
    public async Task The_runs_files_are_removed_and_its_checks_ended_before_its_row()
    {
        _reclaimer.Setup(r => r.ReclaimLocalStateAsync(_run)).Returns(async () =>
        {
            Assert.NotNull(await _db.LoopRuns.GetByIdAsync(_run.Id));
            return true;
        });
        _checks.Setup(c => c.CancelRunAsync(_run.Id)).Returns(async () => Assert.NotNull(await _db.LoopRuns.GetByIdAsync(_run.Id)));

        Assert.Equal(RunDeletion.Deleted, await Deleter().DeleteAsync(_run, Ct));

        Assert.Null(await _db.LoopRuns.GetByIdAsync(_run.Id));
        _checks.Verify(c => c.CancelRunAsync(_run.Id), Times.Once);
        _checks.Verify(c => c.ReleaseRun(_run.Id), Times.Once);
    }

    [Fact]
    public async Task A_run_that_is_running_again_keeps_its_row_and_its_checks()
    {
        _run.Status = LoopRunStatus.Running;
        await _db.Context.SaveChangesAsync(Ct);

        Assert.Equal(RunDeletion.NotFound, await Deleter().DeleteAsync(_run, Ct));

        Assert.NotNull(await _db.LoopRuns.GetByIdAsync(_run.Id));
        _checks.Verify(c => c.CancelRunAsync(It.IsAny<Guid>()), Times.Never);
        _checks.Verify(c => c.ReleaseRun(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task A_run_whose_files_could_not_be_removed_keeps_its_row_and_its_pending_requests()
    {
        var edit = await SeedRequestAsync(RequestKinds.WorkItemEdit, "edit");
        _reclaimer.Setup(r => r.ReclaimLocalStateAsync(_run)).ReturnsAsync(false);

        Assert.Equal(RunDeletion.FilesLeft, await Deleter().DeleteAsync(_run, Ct));

        Assert.NotNull(await _db.LoopRuns.GetByIdAsync(_run.Id));
        Assert.Equal(RequestStates.Pending, await StateOfAsync(edit));
    }

    [Fact]
    public async Task A_run_with_no_row_is_not_found()
    {
        Assert.True(await _db.LoopRuns.DeleteAsync(_run.Id));

        Assert.Equal(RunDeletion.NotFound, await Deleter().DeleteAsync(_run, Ct));
    }

    [Fact]
    public async Task The_runs_pending_edit_and_deletion_requests_are_withdrawn_and_decided_ones_stay_as_they_are()
    {
        var pending = await SeedRequestAsync(RequestKinds.WorkItemEdit, "pending");
        var decided = await SeedRequestAsync(RequestKinds.WorkItemEdit, "decided");
        await _requests.ClaimApprovalAsync(decided.Id, "someone", null, Ct);
        var deletion = await SeedRequestAsync(RequestKinds.WorkItemDelete, "deletion");

        await Deleter().DeleteAsync(_run, Ct);

        Assert.Equal(RequestStates.Withdrawn, await StateOfAsync(pending));
        Assert.Equal(RequestStates.Withdrawn, await StateOfAsync(deletion));
        Assert.Equal(RequestStates.Approved, await StateOfAsync(decided));
    }

    [Fact]
    public async Task Open_answers_to_the_run_go_stale_though_the_caller_cancels_while_the_row_is_deleted()
    {
        var answer = await SeedRequestAsync(RequestKinds.AnswerRun, "answer",
            new RequestPayloads.AnswerRun(_run.Id, Guid.NewGuid(), "yes", "text", "why").ToJson());
        using var caller = new CancellationTokenSource();
        var runs = new Mock<ILoopRunStore>();
        runs.Setup(s => s.GetByIdAsync(_run.Id)).ReturnsAsync(_run);
        runs.Setup(s => s.DeleteAsync(_run.Id)).Callback(caller.Cancel).ReturnsAsync(true);

        Assert.Equal(RunDeletion.Deleted, await Deleter(runs.Object).DeleteAsync(_run, caller.Token));

        Assert.Equal(RequestStates.Stale, await StateOfAsync(answer));
    }
}
