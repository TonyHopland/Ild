using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Moq;

namespace ILD.Tests;

/// <summary>What is said to use an agent about to be deleted.</summary>
public sealed class AiAgentUsesTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Loops_naming_a_tag_are_listed_and_an_unreachable_WorkItem_Server_is_only_noted()
    {
        var ct = TestContext.Current.CancellationToken;
        var agent = new AiAgent { Id = Guid.NewGuid(), Name = "a" };
        agent.Tags.Add(new AiAgentTag { Name = "Fast", NormalizedName = AiAgentTag.Normalize("Fast") });
        var templates = new Mock<ILoopTemplateStore>();
        templates.Setup(t => t.GetLatestNodeConfigsOfLiveTemplatesAsync()).ReturnsAsync(
        [
            new LatestNodeConfig(Guid.NewGuid(), "Develop", """{"aiProviderTag":"fast"}"""),
            new LatestNodeConfig(Guid.NewGuid(), "Review", """{"aiProviderTag":"slow"}"""),
        ]);
        var items = new Mock<IWorkItemManager>();
        items.Setup(w => w.ListPageAsync(It.IsAny<WorkItemListQuery>())).ThrowsAsync(new HttpRequestException("down"));
        var uses = new AiAgentUses(_db.Fresh(), templates.Object, Mock.Of<IAppSettingStore>(), items.Object);

        var usage = await uses.OfAsync(agent, "someone", ct);

        Assert.Equal(["Loops naming one of its tags: Develop"], usage.Uses);
        Assert.Equal(
            [
                "Work item overrides could not be checked: the WorkItem Server is unreachable",
                "What names its tags (Fast) runs on the default agent afterwards",
            ],
            usage.Notes);
    }
}
