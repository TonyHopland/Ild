using ILD.Core.Services.Interfaces;

namespace ILD.Tests.Fakes;

/// <summary>A concurrency tracker with every provider and agent at its limit.</summary>
internal sealed class AlwaysFullTracker : IAiProviderConcurrencyTracker
{
    public bool HasCapacity(AiSlot slot) => false;
    public bool TryEnter(AiSlot slot) => false;
    public void Exit(AiSlot slot) { }
}
