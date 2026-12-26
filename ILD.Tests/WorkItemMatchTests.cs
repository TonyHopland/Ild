using ILD.Core.Services;
using ILD.Core.Services.Remote;

namespace ILD.Tests;

public sealed class WorkItemMatchTests
{
    private static readonly Guid Stored = Guid.NewGuid();
    private static readonly Guid Repository = Guid.NewGuid();

    // An item from before agents had names stores only an id. Choosing that agent again is refused while its name is shared.
    [Theory]
    [InlineData(true, WorkItemStartBlockKind.SeveralAgentsMatch, "Max")]
    [InlineData(false, WorkItemStartBlockKind.MissingAgent, null)]
    public void An_item_pinned_without_a_name_is_told_what_can_be_done(bool nameIsShared, WorkItemStartBlockKind kind, string? name)
    {
        var item = new RemoteWorkItem
        {
            Status = RemoteWorkItemStatus.Ready,
            StoredRepositoryId = Repository,
            Ild = new RemoteIldBlock { RepositoryAddress = "example.com/owner/repo", LoopName = EveryItemHasALoop.Loop.Name },
            AiProviderOverride = RemoteAiProviderOverrideMode.OverrideAll,
            StoredAiProviderOverrideId = Stored,
        };
        LocalName[] agents = nameIsShared ? [new(Stored, "Max"), new(Guid.NewGuid(), "Max")] : [];

        WorkItemMatch.Apply(item, new RepositoryAddresses([(Repository, "https://example.com/owner/repo.git", [])]), new LocalNames([EveryItemHasALoop.Loop], agents));

        Assert.Equal(new WorkItemStartBlock(kind, name), item.StartBlock);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("example.com/not/here", false)]
    public void Only_an_unconfirmed_brief_keeps_its_stored_repository_for_lists(string? address, bool kept)
    {
        var brief = WorkItemMatch.Brief(new RemoteWorkItemBrief("WI-1", "t", Stored, address), new RepositoryAddresses([]));

        Assert.Equal((null, kept ? Stored : (Guid?)null), (brief.RepositoryId, brief.UnconfirmedRepositoryId));
    }
}
