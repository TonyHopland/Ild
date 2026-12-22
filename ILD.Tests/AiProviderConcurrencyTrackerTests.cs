using ILD.Core.Services.Interfaces;

namespace ILD.Tests;

public class AiProviderConcurrencyTrackerTests
{
    [Fact]
    public void A_claim_refused_by_the_agents_limit_takes_nothing_from_the_providers()
    {
        var tracker = new AiProviderConcurrencyTracker();
        var provider = Guid.NewGuid();
        var own = new AiSlot(provider, 2, Guid.NewGuid(), 1);
        var sibling = new AiSlot(provider, 2, Guid.NewGuid(), 0);
        Assert.True(tracker.TryEnter(own));

        Assert.False(tracker.TryEnter(own));

        Assert.True(tracker.TryEnter(sibling));
    }

    [Fact]
    public void A_claim_refused_by_the_providers_limit_takes_nothing_from_the_agents()
    {
        var tracker = new AiProviderConcurrencyTracker();
        var provider = Guid.NewGuid();
        var own = new AiSlot(provider, 1, Guid.NewGuid(), 1);
        var sibling = new AiSlot(provider, 1, Guid.NewGuid(), 0);
        Assert.True(tracker.TryEnter(sibling));

        Assert.False(tracker.TryEnter(own));

        tracker.Exit(sibling);
        Assert.True(tracker.TryEnter(own));
    }
}
