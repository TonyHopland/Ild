namespace ILD.Core.Services.RunHosts;

/// <summary>A name and email a person set to commit under, as both author and committer. Made by <see cref="TryRead"/>.</summary>
public sealed record CommitIdentity(string Name, string Email)
{
    public const int MaxLength = 256;

    public IReadOnlyDictionary<string, string> Variables => new Dictionary<string, string>
    {
        ["GIT_AUTHOR_NAME"] = Name,
        ["GIT_AUTHOR_EMAIL"] = Email,
        ["GIT_COMMITTER_NAME"] = Name,
        ["GIT_COMMITTER_EMAIL"] = Email,
    };

    /// <summary>
    /// Both values trimmed, or a null identity when both are empty. False, with the reason, when only one is given or either is
    /// not one git can store.
    /// </summary>
    public static bool TryRead(string? name, string? email, out CommitIdentity? identity, out string error)
    {
        var (n, e) = (name?.Trim() ?? string.Empty, email?.Trim() ?? string.Empty);
        identity = null;
        error = Refused("name", name) ?? Refused("email", email) ?? string.Empty;
        if (error.Length > 0) return false;
        if (n.Length == 0 && e.Length == 0) return true;

        if (n.Length == 0 || e.Length == 0)
            error = "Fill in both the commit name and email, or leave both empty.";
        else if (e.Split('@') is not [{ Length: > 0 }, { Length: > 0 }] || e.Any(char.IsWhiteSpace))
            error = "The commit email must look like name@host.";
        else
            identity = new CommitIdentity(n, e);
        return identity is not null;
    }

    private static string? Refused(string field, string? value)
    {
        if (value is null) return null;
        if (value.Any(c => char.IsControl(c) || c is '<' or '>' or '\u2028' or '\u2029'))
            return $"The commit {field} cannot contain line breaks, control characters, '<' or '>'.";
        return value.Trim().Length > MaxLength ? $"The commit {field} must be at most {MaxLength} characters." : null;
    }

    /// <summary><c>Name &lt;email&gt;</c>, the form Settings stores.</summary>
    public override string ToString() => $"{Name} <{Email}>";

    public static CommitIdentity? Parse(string? stored)
        => stored?.Split('<') is [var name, var email] && TryRead(name, email.TrimEnd('>'), out var identity, out _) ? identity : null;
}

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
