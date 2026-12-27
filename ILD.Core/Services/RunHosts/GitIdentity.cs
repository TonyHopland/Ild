namespace ILD.Core.Services.RunHosts;

/// <summary>The git identity agents commit under in a run's or chat's pod or container, which has no <c>.gitconfig</c> to take one from.</summary>
public static class GitIdentity
{
    private const string DefaultName = "ILD Developer";
    private const string DefaultEmail = "ild@localhost";

    public static IReadOnlyDictionary<string, string> From(Func<string, string?> setting)
    {
        string Value(string name, string fallback) => string.IsNullOrWhiteSpace(setting(name)) ? fallback : setting(name)!.Trim();

        var authorName = Value("GIT_AUTHOR_NAME", DefaultName);
        var authorEmail = Value("GIT_AUTHOR_EMAIL", DefaultEmail);
        return new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = authorName,
            ["GIT_AUTHOR_EMAIL"] = authorEmail,
            ["GIT_COMMITTER_NAME"] = Value("GIT_COMMITTER_NAME", authorName),
            ["GIT_COMMITTER_EMAIL"] = Value("GIT_COMMITTER_EMAIL", authorEmail),
        };
    }
}
