using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>The brief form of a taskboard page: only what the Needs you count reads of each item.</summary>
public sealed class WorkItemsControllerBriefPageTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_brief_page_carries_only_what_the_Needs_you_count_reads_and_the_total()
    {
        var repository = Guid.NewGuid();
        var item = new WorkItemView
        {
            Id = "WI-1", Title = "Fix it", Description = "a long description",
            HumanFeedbackReason = "Node Failed", StatusReasonAt = new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc), RepositoryId = repository,
        };
        var manager = new Mock<IWorkItemManager>();
        manager.Setup(m => m.ListPageAsync(It.IsAny<WorkItemListQuery>())).ReturnsAsync(new WorkItemPage([item], 7));
        var controller = TestActors.SignedIn(new WorkItemsController(
            manager.Object, new Mock<ILoopEngine>().Object, new Mock<IWorkItemPreview>().Object, new Mock<IRepositoryManager>().Object,
            _db.LoopRuns, _db.Providers, new Mock<IBranchNameOverrideService>().Object,
            ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(), NullLogger<WorkItemsController>.Instance));

        var brief = Body(await controller.GetPage(["HumanFeedback"], brief: true));
        var full = Body(await controller.GetPage(["HumanFeedback"]));

        Assert.Equal(7, brief.GetProperty("total").GetInt32());
        var row = Assert.Single(brief.GetProperty("items").EnumerateArray());
        Assert.Equal(["Claim", "CreatedAt", "HumanFeedbackReason", "Id", "RepositoryId", "StatusReasonAt", "UpdatedAt"],
            row.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("WI-1", row.GetProperty("Id").GetString());
        Assert.Equal(repository, row.GetProperty("RepositoryId").GetGuid());
        Assert.True(Assert.Single(full.GetProperty("items").EnumerateArray()).TryGetProperty("Description", out _));
    }

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value);
}
