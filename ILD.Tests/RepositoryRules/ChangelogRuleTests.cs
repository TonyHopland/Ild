using System.Text.RegularExpressions;

namespace ILD.Tests.RepositoryRules;

/// <summary>An Unreleased entry is one bold sentence a user would notice, not the story of the change.</summary>
public sealed partial class ChangelogRuleTests
{
    private const int MaxLength = 300;

    private const string Rule =
        "A CHANGELOG.md entry says in one bold sentence what a user notices, e.g. \"- **Stop a chat reply mid-flight.** A red stop "
        + "square sits beside Send while a turn is running.\" Leave out how it works, why, and links, and leave out changes no user sees:";

    /// <summary>Entries longer than the limit from before the rule was checked. They leave with the 0.33.0 release; add none.</summary>
    private static readonly string[] LongFromBefore =
    [
        "- **Six header tabs, and a username menu",
        "- **Large loops are readable in the Loop Editor",
        "- **A new instance shows a \"Set up ILD\" checklist",
        "- **AI providers and agents now hold one JSON",
    ];

    internal static List<string> Entries(string changelog)
    {
        var unreleased = Section().Match(changelog).Value;
        return [.. Entry().Matches(unreleased).Select(m => Whitespace().Replace(m.Value.Trim(), " "))];
    }

    internal static IEnumerable<string> Problems(string entry)
    {
        var shown = entry[..Math.Min(entry.Length, 70)];
        if (!entry.StartsWith("- **", StringComparison.Ordinal)) yield return $"does not open with a bold sentence: {shown}";
        if (entry.Length > MaxLength && !LongFromBefore.Any(entry.StartsWith)) yield return $"{entry.Length} characters, over {MaxLength}: {shown}";
        if (Link().IsMatch(entry)) yield return $"has a link or an ADR/issue reference: {shown}";
        foreach (Match mechanism in Mechanism().Matches(entry)) yield return $"names internals ({mechanism.Value}): {shown}";
    }

    [Fact]
    public void Unreleased_entries_are_short_bold_and_free_of_links_and_internals()
        => RepositoryFiles.AssertNone(Entries(RepositoryFiles.Read("CHANGELOG.md")).SelectMany(Problems), Rule);

    [Fact]
    public void The_rule_catches_a_post_mortem_and_passes_the_same_change_told_briefly()
    {
        Assert.Empty(Problems("- **Stop a chat reply mid-flight.** A red stop square sits beside **Send** while a turn is running and cancels it."));
        Assert.Equal(3, Problems("- Stop a reply over `POST /api/v1/chat/{id}/interrupt`, see [ADR-0011](docs/adr/0011-context-aware-chat.md).").Count());
        Assert.Single(Problems("- **A chat can be stopped.** " + new string('x', MaxLength)));
    }

    [GeneratedRegex(@"^## \[Unreleased\].*?(?=^## \[|\z)", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex Section();

    [GeneratedRegex(@"^- .*?(?=^- |^#|^\s*$|\z)", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex Entry();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\]\(|https?://\w|\bADR-\d|(?<!\w)#\d+\b|\bWI-\d")]
    private static partial Regex Link();

    [GeneratedRegex(@"\b(?:GET|POST|PUT|DELETE|PATCH) /[^\s`]*|/api/v\d[^\s`]*|\b[\w/.-]+\.(?:cs|tsx?|csproj)\b|\b(?:[A-Z][a-z0-9]+){2,}(?:Service|Controller|Store|Adapter|Manager|Tests?|Dto|Request|Response)\b")]
    private static partial Regex Mechanism();
}
