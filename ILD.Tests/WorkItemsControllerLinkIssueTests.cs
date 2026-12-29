using System.Linq.Expressions;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>Linking an issue by hand: a refusal is a 400 with its message, an unknown item a 404.</summary>
public class WorkItemsControllerLinkIssueTests
{
    private static (WorkItemsController controller, Mock<IWorkItemManager> mgr, TestDb db) Build()
    {
        var db = new TestDb();
        var mgr = new Mock<IWorkItemManager>();
        var controller = TestActors.SignedIn(new WorkItemsController(
            mgr.Object,
            new Mock<ILoopEngine>().Object,
            new Mock<IWorkItemPreview>().Object,
            new Mock<IRepositoryManager>().Object,
            db.LoopRuns,
            db.Providers,
            new Mock<IBranchNameOverrideService>().Object,
            ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(),
            NullLogger<WorkItemsController>.Instance));
        return (controller, mgr, db);
    }

    private static Expression<Func<IWorkItemManager, Task<bool>>> Link(string workItemId, string issueUrl)
        => m => m.UpdateAsync(It.IsAny<WorkItemActor>(), workItemId, null, null, null, null, null, null, null, null, issueUrl, true);

    [Fact]
    public async Task A_link_is_trimmed_and_accepted()
    {
        var (controller, mgr, db) = Build();
        using var _ = db;
        mgr.Setup(Link("w", "https://x.test/o/r/issues/1")).ReturnsAsync(true);

        var result = await controller.LinkIssue("w", new LinkIssueRequest { IssueUrl = "  https://x.test/o/r/issues/1 " });

        Assert.IsType<OkResult>(result);
        mgr.VerifyAll();
    }

    [Fact]
    public async Task A_refused_link_is_a_400_with_the_reason()
    {
        var (controller, mgr, db) = Build();
        using var _ = db;
        mgr.Setup(Link("w", "https://elsewhere.test/i/1"))
            .ThrowsAsync(new IssueLinkRefusedException("This is not the address of an issue on GitHub."));

        var result = await controller.LinkIssue("w", new LinkIssueRequest { IssueUrl = "https://elsewhere.test/i/1" });

        var obj = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("This is not the address of an issue on GitHub.", obj.Value!.GetType().GetProperty("error")!.GetValue(obj.Value));
    }

    [Fact]
    public async Task An_unknown_item_is_a_404()
    {
        var (controller, mgr, db) = Build();
        using var _ = db;
        mgr.Setup(Link("nope", "")).ReturnsAsync(false);

        Assert.IsType<NotFoundResult>(await controller.LinkIssue("nope", new LinkIssueRequest { IssueUrl = "" }));
    }
}
