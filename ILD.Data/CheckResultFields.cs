namespace ILD.Data;

/// <summary>
/// The one definition of what a Check node reports, and so of the <c>{{Checks.*}}</c> placeholders that read it:
/// <c>{{Checks.Status}}</c> and <c>{{Checks.Summary}}</c> for all the checks, <c>{{Checks.&lt;check&gt;.&lt;Field&gt;}}</c>
/// for one. The renderer and the template validator read these names from here; the loop authoring guide, a fixed
/// text, lists them by hand and a test keeps it in step.
/// </summary>
public static class CheckResultFields
{
    public const string Prefix = "Checks.";

    /// <summary>Overall status: <c>passed</c> when every check not on demand passed, <c>failed</c> when one is red, otherwise <c>not run at current tree</c>.</summary>
    public const string Status = "Status";

    /// <summary>Every check not on demand on a few lines, with its warnings: what the Check node outputs.</summary>
    public const string Summary = "Summary";

    public const string TreeHash = "TreeHash";
    public const string Attempts = "Attempts";
    public const string FailedTests = "FailedTests";
    public const string FlakyTests = "FlakyTests";
    public const string DefinitionChanged = "DefinitionChanged";

    /// <summary>The fields of <c>{{Checks.Status}}</c> and <c>{{Checks.Summary}}</c>, which take no check name.</summary>
    public static readonly IReadOnlyList<string> Overall = [Status, Summary];

    /// <summary>The fields of one check, as in <c>{{Checks.unit.FailedTests}}</c>.</summary>
    public static readonly IReadOnlyList<string> PerCheck = [Status, TreeHash, Attempts, FailedTests, FlakyTests, DefinitionChanged];

    /// <summary>What a check with no result at the current tree reports as its status.</summary>
    public const string NotRun = "not run at current tree";
}
