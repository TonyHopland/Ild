using ILD.Api.Controllers;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Tests.Integration;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace ILD.Tests;

/// <summary>
/// The routes that do something to a work item but make no request (ADR-0050): pulling its branch, starting and stopping its preview
/// and services, changing a service's config and taking back a queued pull-request write need Act on work items not off and the item
/// inside the caller's scope. The loop run reads follow the one read gate.
/// </summary>
public sealed class AgentActRoutesTests : IDisposable
{
    private const string Mine = "WI-1";
    private const string Listed = "WI-2";
    private const string Other = "WI-3";

    private readonly TestDb _db = new();
    private readonly Mock<IWorkItemPreview> _preview = new();
    private readonly Mock<IWorkItemManager> _manager = new();

    public AgentActRoutesTests()
    {
        _manager.Setup(m => m.GetWorkItemAsync(It.IsAny<string>())).ReturnsAsync((string id) => new WorkItemView
        {
            Id = id, WorktreePath = "/tmp/worktrees/wi", CreatedByExternalGrantId = id == Mine ? _grant : null,
        });
    }

    private Guid _grant = Guid.NewGuid();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AgentController> GrantAsync(Action<ActorPermissions> set)
    {
        var permissions = ActorPermissions.AllOff();
        set(permissions);
        _db.Context.ExternalAgentGrants.Add(new ExternalAgentGrant
        {
            Id = _grant, Name = "ext", TokenHash = Guid.NewGuid().ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = permissions,
        });
        _db.Context.ActorSelectedWorkItems.Add(new ActorSelectedWorkItem { Id = Guid.NewGuid(), ExternalAgentGrantId = _grant, WorkItemId = Listed, AddedAt = DateTime.UtcNow });
        await _db.Context.SaveChangesAsync(Ct);
        return Controller(AgentTokenTestExtensions.AgentPrincipal(AgentTokenSource.Grant, _grant));
    }

    private async Task<AgentController> ChatAsync(Action<ActorPermissions> set)
    {
        var permissions = ActorPermissions.AllOff();
        set(permissions);
        var chat = new ChatSession { Id = Guid.NewGuid(), UserId = "user", AiProviderId = Guid.NewGuid(), ProviderType = "claude-code", Permissions = permissions };
        _db.Context.ChatSessions.Add(chat);
        await _db.Context.SaveChangesAsync(Ct);
        return Controller(AgentTokenTestExtensions.AgentPrincipal(AgentTokenSource.Chat, chat.Id));
    }

    private AgentController Controller(System.Security.Claims.ClaimsPrincipal user) => new(
        _manager.Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns, _db.Context, _preview.Object,
        new Mock<IChatLoopScratchpad>().Object, new Mock<IChatNotifier>().Object, AgentSessions.Resolver(_db, _manager.Object),
        AgentSessions.Actors(_db, _manager.Object))
    {
        ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = user } },
    };

    private static LoopRunDigest Digest() => new(Guid.NewGuid(), "WI", LoopRunStatus.Completed, false, false, null, null, false, Guid.NewGuid(), "t", 1, DateTime.UtcNow, null, null, 0, 0, 0, null, [], [], null);

    private static int StatusOf(IActionResult result) => result is ObjectResult o ? o.StatusCode ?? 200 : 200;

    [Fact]
    public async Task A_chat_with_acting_off_cannot_pull_a_branch_or_touch_a_preview_or_withdraw_a_write()
    {
        var chat = await ChatAsync(p => p.Scope = ActorScope.All);

        Assert.Equal(403, StatusOf(await chat.PullBranch(Mine, Ct)));
        Assert.Equal(403, StatusOf(await chat.StartPreview(Mine, null)));
        Assert.Equal(403, StatusOf(await chat.StopPreview(Mine)));
        Assert.Equal(403, StatusOf(await chat.StartPreviewService(Mine, "web", null)));
        Assert.Equal(403, StatusOf(await chat.StopPreviewService(Mine, "web")));
        Assert.Equal(403, StatusOf(await chat.UpdatePreviewServiceConfig(Mine, "web", new WorktreePreviewServiceConfigUpdateRequest { Config = "{}" })));
        Assert.Equal(403, StatusOf(await chat.WithdrawQueuedPrWrite(Mine, "w1", Mock.Of<IPrReviewService>())));
        Assert.Empty(_preview.Invocations);
        _manager.Verify(m => m.PullBranchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_grant_with_acting_off_is_refused_on_its_own_item_too()
    {
        var grant = await GrantAsync(p => p.Scope = ActorScope.Selected);

        Assert.Equal(403, StatusOf(await grant.PullBranch(Mine, Ct)));
        Assert.Equal(403, StatusOf(await grant.StopPreview(Listed)));
    }

    [Fact]
    public async Task A_chat_that_may_act_is_held_to_its_scope()
    {
        var chat = await ChatAsync(p => { p.ActOnWorkItems = ActorPermissionState.Allow; p.Scope = ActorScope.Own; });

        Assert.Equal(403, StatusOf(await chat.PullBranch(Other, Ct)));
        Assert.Equal(403, StatusOf(await chat.StopPreview(Other)));
        Assert.Empty(_preview.Invocations);
    }

    [Fact]
    public async Task A_grant_that_may_act_reaches_its_own_and_its_listed_items_and_no_other()
    {
        _preview.Setup(p => p.StopAsync(It.IsAny<string>())).ReturnsAsync(PreviewResult<WorktreePreviewResponse>.Ok(new WorktreePreviewResponse { State = "stopped" }));
        var grant = await GrantAsync(p => { p.ActOnWorkItems = ActorPermissionState.Ask; p.Scope = ActorScope.Selected; });

        Assert.Equal(200, StatusOf(await grant.StopPreview(Mine)));
        Assert.Equal(200, StatusOf(await grant.StopPreview(Listed)));
        Assert.Equal(403, StatusOf(await grant.StopPreview(Other)));
        _preview.Verify(p => p.StopAsync(Other), Times.Never);
    }

    [Fact]
    public async Task A_grant_with_a_selected_scope_can_withdraw_a_write_it_queued_on_a_listed_item()
    {
        var reviews = new Mock<IPrReviewService>();
        reviews.Setup(r => r.WithdrawAsync(Listed, "w1", null, null, _grant)).ReturnsAsync(new RemotePrWriteResult(true, "w1", null));
        var grant = await GrantAsync(p => { p.ActOnWorkItems = ActorPermissionState.Allow; p.Scope = ActorScope.Selected; });

        var result = await grant.WithdrawQueuedPrWrite(Listed, "w1", reviews.Object);

        Assert.Equal(200, StatusOf(result));
        reviews.Verify(r => r.WithdrawAsync(Listed, "w1", null, null, _grant), Times.Once);
        Assert.Equal(403, StatusOf(await grant.WithdrawQueuedPrWrite(Other, "w1", reviews.Object)));
    }

    // ---- loop run reads ----

    private async Task<Guid> RunOnAsync(string workItemId)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = workItemId, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.Completed, RecoveryPolicy = RecoveryPolicy.AutoResume };
        _db.Context.AddRange(template, version, run);
        await _db.Context.SaveChangesAsync(Ct);
        return run.Id;
    }

    [Fact]
    public async Task A_selected_scope_grant_reads_the_runs_of_a_listed_item_and_not_of_another()
    {
        var listed = await RunOnAsync(Listed);
        var other = await RunOnAsync(Other);
        var digests = new Mock<ILoopRunDigestService>();
        digests.Setup(d => d.GetAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(Digest());
        var grant = await GrantAsync(p => p.Scope = ActorScope.Selected);

        Assert.IsType<OkObjectResult>(await grant.GetLoopRun(listed.ToString(), digests.Object, Ct, fullText: true));
        Assert.Equal(403, StatusOf(await grant.GetLoopRun(other.ToString(), digests.Object, Ct)));
        digests.Verify(d => d.GetAsync(other, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        digests.Verify(d => d.GetAsync(listed, true, It.IsAny<CancellationToken>()), Times.Once);

        Assert.IsType<OkObjectResult>(await grant.ListLoopRuns(Listed));
        Assert.Equal(403, StatusOf(await grant.ListLoopRuns(Other)));
        Assert.Equal(403, StatusOf(await grant.ListLoopRuns()));
    }

    [Fact]
    public async Task A_chat_reads_the_runs_of_any_item_with_the_full_text_whatever_its_permissions()
    {
        var other = await RunOnAsync(Other);
        var digests = new Mock<ILoopRunDigestService>();
        digests.Setup(d => d.GetAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(Digest());
        var chat = await ChatAsync(p => p.Scope = ActorScope.Own);

        Assert.IsType<OkObjectResult>(await chat.GetLoopRun(other.ToString(), digests.Object, Ct, fullText: true));

        digests.Verify(d => d.GetAsync(other, true, It.IsAny<CancellationToken>()), Times.Once);
    }
}
