using ILD.Core.Services;
using ILD.Core.Services.Interfaces;

namespace ILD.Tests;

/// <summary>
/// For tests of queueing that are not about loops: the tags of every item name <see cref="Loop"/>,
/// so it can be queued whatever they are.
/// </summary>
internal sealed class EveryItemHasALoop(TestDb? db = null) : ILocalNameBook
{
    public static readonly LocalName Loop = new(Guid.NewGuid(), "Any loop");

    public Task<LocalNames> ReadAsync(CancellationToken ct = default)
        => Task.FromResult<LocalNames>(new Names(db?.Context.AiAgents.Select(a => new LocalName(a.Id, a.Name)).ToList() ?? []));

    private sealed class Names(IReadOnlyList<LocalName> agents) : LocalNames([Loop], agents)
    {
        public override IReadOnlyList<LocalName> LoopsTagged(IReadOnlyList<string> tags) => [Loop];
    }
}
