using ILD.Core.Services.Remote;

namespace ILD.Tests;

/// <summary>
/// For tests of queueing that are not about loops: every item is taken to name one,
/// so it can be queued whatever its tags.
/// </summary>
internal sealed class EveryItemHasALoop : ILoopTemplateResolver
{
    public LoopTemplateResolution Resolve(IReadOnlyList<string> tags)
        => new(LoopTemplateResolutionKind.Single, Guid.NewGuid(), Array.Empty<string>());
}
