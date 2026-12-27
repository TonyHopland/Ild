using ILD.Tests.Fakes;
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
/// The routes that do something to a work item but make no request (ADR-0051): pulling its branch, starting and stopping its preview
/// and services, changing a service's config and taking back a queued pull-request write are decided by Manage runs: off refuses, a chat on Allow acts on any item, a chat on Ask and a grant act inside their scope, and
/// taking back a write the caller queued itself holds whatever the scope. The loop run reads follow the one read gate.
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

    private async Task<AgentControllers> GrantAsync(Action<ActorPermissions> set)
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

    private async Task<AgentControllers> ChatAsync(Action<ActorPermissions> set)
    {
        var permissions = ActorPermissions.AllOff();
        set(permissions);
        var chat = new ChatSession { Id = Guid.NewGuid(), UserId = "user", AiAgentId = Guid.NewGuid(), ProviderType = "claude-code", Permissions = permissions };
        _db.Context.ChatSessions.Add(chat);
        _db.Context.ActorSelectedWorkItems.Add(new ActorSelectedWorkItem { Id = Guid.NewGuid(), ChatSessionId = chat.Id, WorkItemId = Listed, AddedAt = DateTime.UtcNow });
        await _db.Context.SaveChangesAsync(Ct);
        return Controller(AgentTokenTestExtensions.AgentPrincipal(AgentTokenSource.Chat, chat.Id));
    }

    private AgentControllers Controller(System.Security.Claims.ClaimsPrincipal user) => new(
        _manager.Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns, _db.Context, _preview.Object,
        AgentSessions.Resolver(_db, _manager.Object),
        AgentSessions.Actors(_db, _manager.Object))
    {
        ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = user } },
    };

    private static LoopRunDigest Digest() => new(Guid.NewGuid(), "WI", LoopRunStatus.Completed, false, false, null, null, false, Guid.NewGuid(), "t", 1, DateTime.UtcNow, null, null, 0, 0, 0, null, [], [], null, []);

    private static int StatusOf(IActionResult result) => result is ObjectResult o ? o.StatusCode ?? 200 : 200;

    private void StopsPreviews()
        => _preview.Setup(p => p.StopAsync(It.IsAny<string>())).ReturnsAsync(PreviewResult<WorktreePreviewResponse>.Ok(new WorktreePreviewResponse { State = "stopped" }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_actor_with_manage_runs_off_cannot_pull_a_branch_or_touch_a_preview_whatever_its_scope(bool chatNotGrant)
    {
        var actor = chatNotGrant ? await ChatAsync(p => p.Scope = ActorScope.All) : await GrantAsync(p => p.Scope = ActorScope.All);

        Assert.Equal(403, StatusOf(await actor.Worktree.PullBranch(Mine, Ct)));
        Assert.Equal(403, StatusOf(await actor.Preview.StartPreview(Mine, null)));
        Assert.Equal(403, StatusOf(await actor.Preview.StopPreview(Mine)));
        Assert.Equal(403, StatusOf(await actor.Preview.StartPreviewService(Mine, "web", null)));
        Assert.Equal(403, StatusOf(await actor.Preview.StopPreviewService(Mine, "web")));
        Assert.Equal(403, StatusOf(await actor.Preview.UpdatePreviewServiceConfig(Mine, "web", new WorktreePreviewServiceConfigUpdateRequest { Config = "{}" })));
        Assert.Empty(_preview.Invocations);
        _manager.Verify(m => m.PullBranchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_chat_on_allow_acts_on_any_item_whatever_its_scope()
    {
        StopsPreviews();
        var chat = await ChatAsync(p => { p.ManageRuns = ActorPermissionState.Allow; p.Scope = ActorScope.Own; });

        Assert.Equal(200, StatusOf(await chat.Preview.StopPreview(Other)));
        _preview.Verify(p => p.StopAsync(Other), Times.Once);
    }

    [Fact]
    public async Task A_chat_on_ask_acts_inside_its_scope_and_is_refused_outside_it()
    {
        StopsPreviews();
        var chat = await ChatAsync(p => { p.ManageRuns = ActorPermissionState.Ask; p.Scope = ActorScope.Selected; });

        Assert.Equal(200, StatusOf(await chat.Preview.StopPreview(Listed)));
        Assert.Equal(403, StatusOf(await chat.Preview.StopPreview(Other)));
        Assert.Equal(403, StatusOf(await chat.Worktree.PullBranch(Other, Ct)));
        _preview.Verify(p => p.StopAsync(Other), Times.Never);
    }

    [Theory]
    [InlineData(ActorPermissionState.Ask)]
    [InlineData(ActorPermissionState.Allow)]
    public async Task A_grant_acts_inside_its_scope_only_on_ask_and_on_allow(ActorPermissionState state)
    {
        StopsPreviews();
        var grant = await GrantAsync(p => { p.ManageRuns = state; p.Scope = ActorScope.Selected; });

        Assert.Equal(200, StatusOf(await grant.Preview.StopPreview(Mine)));
        Assert.Equal(200, StatusOf(await grant.Preview.StopPreview(Listed)));
        Assert.Equal(403, StatusOf(await grant.Preview.StopPreview(Other)));
        _preview.Verify(p => p.StopAsync(Other), Times.Never);
    }

    [Fact]
    public async Task A_grant_on_allow_with_scope_own_is_refused_on_an_item_it_did_not_create()
    {
        StopsPreviews();
        var grant = await GrantAsync(p => { p.ManageRuns = ActorPermissionState.Allow; p.Scope = ActorScope.Own; });

        Assert.Equal(200, StatusOf(await grant.Preview.StopPreview(Mine)));
        Assert.Equal(403, StatusOf(await grant.Preview.StopPreview(Listed)));
    }

    [Theory]
    [InlineData(ActorPermissionState.Off)]
    [InlineData(ActorPermissionState.Ask)]
    [InlineData(ActorPermissionState.Allow)]
    public async Task A_grant_takes_back_a_write_it_queued_on_any_item_whatever_its_switch_and_scope(ActorPermissionState state)
    {
        var reviews = new Mock<IPrReviewService>();
        reviews.Setup(r => r.WithdrawAsync(Other, "w1", null, null, _grant)).ReturnsAsync(new RemotePrWriteResult(true, "w1", null));
        var grant = await GrantAsync(p => { p.ManageRuns = state; p.Scope = ActorScope.Own; });

        var result = await grant.PrReview.WithdrawQueuedPrWrite(Other, "w1", reviews.Object);

        Assert.Equal(200, StatusOf(result));
        reviews.Verify(r => r.WithdrawAsync(Other, "w1", null, null, _grant), Times.Once);
    }

    private void AllowsEveryAct()
    {
        var ok = PreviewResult<WorktreePreviewResponse>.Ok(new WorktreePreviewResponse { State = "running" });
        _preview.Setup(p => p.StartAsync(It.IsAny<string>(), It.IsAny<WorktreePreviewStartRequest?>(), It.IsAny<CancellationToken>())).ReturnsAsync(ok);
        _preview.Setup(p => p.StopAsync(It.IsAny<string>())).ReturnsAsync(ok);
        _preview.Setup(p => p.StartServiceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WorktreePreviewStartRequest?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(ok);
        _preview.Setup(p => p.StopServiceAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(ok);
        _preview.Setup(p => p.UpdateServiceConfigAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WorktreePreviewServiceConfigUpdateRequest?>()))
            .ReturnsAsync(PreviewResult<WorktreePreviewServiceConfigResponse>.Ok(new WorktreePreviewServiceConfigResponse { Service = "web" }));
        _manager.Setup(m => m.PullBranchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PullBranchResult(PullBranchOutcome.Updated, "b", "ok", []));
    }

    private static async Task<int[]> ActsOnAsync(AgentControllers actor, string id) =>
    [
        StatusOf(await actor.Worktree.PullBranch(id, Ct)),
        StatusOf(await actor.Preview.StartPreview(id, null)),
        StatusOf(await actor.Preview.StopPreview(id)),
        StatusOf(await actor.Preview.StartPreviewService(id, "web", null)),
        StatusOf(await actor.Preview.StopPreviewService(id, "web")),
        StatusOf(await actor.Preview.UpdatePreviewServiceConfig(id, "web", new WorktreePreviewServiceConfigUpdateRequest { Config = "{}" })),
    ];

    [Theory]
    [InlineData(true, ActorPermissionState.Ask, ActorScope.Own, Other, false)]
    [InlineData(true, ActorPermissionState.Ask, ActorScope.Selected, Listed, true)]
    [InlineData(true, ActorPermissionState.Ask, ActorScope.Selected, Other, false)]
    [InlineData(true, ActorPermissionState.Allow, ActorScope.Own, Other, true)]
    [InlineData(true, ActorPermissionState.Allow, ActorScope.Selected, Other, true)]
    [InlineData(false, ActorPermissionState.Ask, ActorScope.Own, Mine, true)]
    [InlineData(false, ActorPermissionState.Ask, ActorScope.Own, Other, false)]
    [InlineData(false, ActorPermissionState.Ask, ActorScope.Selected, Listed, true)]
    [InlineData(false, ActorPermissionState.Ask, ActorScope.Selected, Other, false)]
    [InlineData(false, ActorPermissionState.Allow, ActorScope.Own, Mine, true)]
    [InlineData(false, ActorPermissionState.Allow, ActorScope.Own, Other, false)]
    [InlineData(false, ActorPermissionState.Allow, ActorScope.Selected, Listed, true)]
    [InlineData(false, ActorPermissionState.Allow, ActorScope.Selected, Other, false)]
    [InlineData(false, ActorPermissionState.Allow, ActorScope.All, Other, true)]
    public async Task Every_act_no_request_can_stand_in_for_is_done_or_refused_as_the_rule_says(
        bool chatNotGrant, ActorPermissionState state, ActorScope scope, string item, bool done)
    {
        AllowsEveryAct();
        var actor = chatNotGrant ? await ChatAsync(p => { p.ManageRuns = state; p.Scope = scope; }) : await GrantAsync(p => { p.ManageRuns = state; p.Scope = scope; });

        var statuses = await ActsOnAsync(actor, item);

        Assert.All(statuses, s => Assert.Equal(done ? 200 : 403, s));
    }

    [Theory]
    [InlineData(ActorPermissionState.Off)]
    [InlineData(ActorPermissionState.Ask)]
    [InlineData(ActorPermissionState.Allow)]
    public async Task A_chat_takes_back_a_write_it_queued_on_any_item_whatever_its_switch_and_scope(ActorPermissionState state)
    {
        var reviews = new Mock<IPrReviewService>();
        var chat = await ChatAsync(p => { p.ManageRuns = state; p.Scope = ActorScope.Own; });
        var chatId = _db.Context.ChatSessions.Single().Id;
        reviews.Setup(r => r.WithdrawAsync(Other, "w1", null, chatId, null)).ReturnsAsync(new RemotePrWriteResult(true, "w1", null));

        var result = await chat.PrReview.WithdrawQueuedPrWrite(Other, "w1", reviews.Object);

        Assert.Equal(200, StatusOf(result));
        reviews.Verify(r => r.WithdrawAsync(Other, "w1", null, chatId, null), Times.Once);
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

        Assert.IsType<OkObjectResult>(await grant.LoopRuns.GetLoopRun(listed.ToString(), digests.Object, Ct, fullText: true));
        Assert.Equal(403, StatusOf(await grant.LoopRuns.GetLoopRun(other.ToString(), digests.Object, Ct)));
        digests.Verify(d => d.GetAsync(other, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        digests.Verify(d => d.GetAsync(listed, true, It.IsAny<CancellationToken>()), Times.Once);

        Assert.IsType<OkObjectResult>(await grant.LoopRuns.ListLoopRuns(Listed));
        Assert.Equal(403, StatusOf(await grant.LoopRuns.ListLoopRuns(Other)));
        Assert.Equal(403, StatusOf(await grant.LoopRuns.ListLoopRuns()));
    }

    [Fact]
    public async Task A_chat_reads_the_runs_of_any_item_with_the_full_text_whatever_its_permissions()
    {
        var other = await RunOnAsync(Other);
        var digests = new Mock<ILoopRunDigestService>();
        digests.Setup(d => d.GetAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(Digest());
        var chat = await ChatAsync(p => p.Scope = ActorScope.Own);

        Assert.IsType<OkObjectResult>(await chat.LoopRuns.GetLoopRun(other.ToString(), digests.Object, Ct, fullText: true));

        digests.Verify(d => d.GetAsync(other, true, It.IsAny<CancellationToken>()), Times.Once);
    }
}
