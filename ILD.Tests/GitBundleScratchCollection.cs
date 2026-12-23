using Xunit;

namespace ILD.Tests;

/// <summary>
/// Tests that assert on what the orchestrator's private <c>git-bundles</c> directory holds. Every
/// <c>RepositoryManager</c> in the test process shares it, so a bundle another test made would show up in
/// their before/after difference. They run one at a time and after every parallel test, so nothing else
/// writes there while they look. A test that only writes bundles belongs outside.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GitBundleScratchCollection
{
    public const string Name = "GitBundleScratch";
}
