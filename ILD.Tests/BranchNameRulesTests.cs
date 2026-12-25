using ILD.Core.Services.Implementations;

namespace ILD.Tests;

public class BranchNameRulesTests
{
    [Theory]
    [InlineData("release/1.0")]
    [InlineData("a/b/c-d_e.f")]
    public void Accepts_names_git_accepts(string name)
        => Assert.Null(BranchNameRules.Validate(name));

    [Theory]
    [InlineData("release/1.0", "release/1.0", "master", "the base branch")]
    [InlineData(" master ", "release/1.0", "master", "the repository's default branch")]
    [InlineData("main", null, null, "the repository's default branch")]
    [InlineData("main", null, "master", null)]
    [InlineData("Master", null, "master", null)]
    public void The_base_and_default_branch_are_no_branch_name(
        string name, string? baseBranch, string? defaultBranch, string? refusedAs)
    {
        var problem = BranchNameRules.RefuseReservedBranch(name, baseBranch, defaultBranch);

        if (refusedAs is null) Assert.Null(problem);
        else Assert.Contains(refusedAs, problem);
    }

    [Theory]
    // git check-ref-format's rules, in the order a human is likely to trip them.
    [InlineData("feature foo")]        // space
    [InlineData("feature\tfoo")]       // control character
    [InlineData("feature~1")]
    [InlineData("feature^1")]
    [InlineData("feature:foo")]
    [InlineData("feature?")]
    [InlineData("feature*")]
    [InlineData("feature[1]")]
    [InlineData("feature\\foo")]       // backslash: legal to git, a path split to us
    [InlineData("feature/../escape")]
    [InlineData("feature@{1}")]
    [InlineData("@")]
    [InlineData("-feature")]
    [InlineData("/feature")]
    [InlineData("feature/")]
    [InlineData("feature//foo")]
    [InlineData("feature.")]
    [InlineData("feature/.hidden")]
    [InlineData("feature/foo.lock")]
    public void Rejects_names_git_rejects(string name)
        => Assert.NotNull(BranchNameRules.Validate(name));

    [Fact]
    public void Rejects_a_name_that_is_not_there()
        => Assert.NotNull(BranchNameRules.Validate(null));

    [Fact]
    public void Rejects_a_name_longer_than_the_run_branch_column()
    {
        // A name that cannot be persisted on LoopRun.BranchName is no use even
        // if git would take it.
        Assert.Null(BranchNameRules.Validate(new string('a', BranchNameRules.MaxLength)));
        Assert.NotNull(BranchNameRules.Validate(new string('a', BranchNameRules.MaxLength + 1)));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("  feature/foo  ", "feature/foo")]
    public void Normalize_collapses_blank_to_no_override(string? raw, string? expected)
        => Assert.Equal(expected, BranchNameRules.Normalize(raw));
}
