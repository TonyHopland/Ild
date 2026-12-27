using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;

namespace ILD.Tests;

/// <summary>The one gate every merge path goes through: the operator's, a grant's and ILD's own.</summary>
public class PrMergeGateTests
{
    private static RemotePrSnapshot Green()
        => new RemotePrSnapshot("t", "b", "open", false, true, "clean", RemotePrCiStatus.Passed,
            Array.Empty<RemotePrCheck>(), false, false,
            Array.Empty<RemotePrConversationEntry>(), DateTime.UtcNow) with { Draft = false, MergeBlocked = false, HeadSha = "head-1" };

    [Fact]
    public void A_green_open_pull_request_with_a_head_may_merge()
    {
        Assert.Null(PrMergeGate.Refusal(Green()));
        Assert.True(PrMergeGate.MayMerge(Green()));
    }

    [Fact]
    public void A_work_items_pull_request_status_carries_why_it_may_not_be_merged()
    {
        Assert.Null(WorkItemPrStatus.From(Green())!.MergeRefusal);

        var noCi = Green() with { Ci = RemotePrCiStatus.None };

        Assert.Equal(PrMergeGate.Refusal(noCi), WorkItemPrStatus.From(noCi)!.MergeRefusal);
    }

    [Fact]
    public void Changes_requested_refuses_whatever_else_is_true()
    {
        var snapshot = Green() with { ChangesRequested = true };

        Assert.Equal("A reviewer requested changes on the pull request.", PrMergeGate.Refusal(snapshot));
        Assert.False(PrMergeGate.MayMerge(snapshot));
    }

    [Fact]
    public void A_pull_request_that_could_not_be_read_in_full_is_refused_and_says_what_is_missing()
        => Assert.Contains("reviews", PrMergeGate.Refusal(Green() with { Unreadable = "reviews" }));

    [Fact]
    public void A_snapshot_that_names_no_head_commit_cannot_be_pinned_and_is_refused()
    {
        Assert.Contains("cannot be pinned", PrMergeGate.Refusal(Green() with { HeadSha = null }));
        Assert.Contains("cannot be pinned", PrMergeGate.Refusal(Green() with { HeadSha = "" }));
    }

    [Fact]
    public void A_draft_and_a_failed_CI_are_refused_with_their_own_reasons()
    {
        Assert.Equal("The pull request is a draft.", PrMergeGate.Refusal(Green() with { Draft = true }));
        Assert.Equal("CI has failed on the pull request.", PrMergeGate.Refusal(Green() with { Ci = RemotePrCiStatus.Failed }));
    }
}
