using System.Text;
using System.Text.RegularExpressions;

namespace ILD.Core.Documentation;

/// <summary>
/// The user and operator documentation built into ILD: the repository's own <c>docs/</c> files, embedded by
/// ILD.Core.csproj, so the text always matches the running version. A topic is a file, or one of its <c>##</c> to
/// <c>####</c> headings as <c>file#slug</c>, with the slug GitHub gives the heading.
/// </summary>
public static partial class UserDocumentation
{
    /// <summary>The most characters of documentation one answer holds.</summary>
    public const int MaxPartLength = 8000;

    private static readonly string[] Files = ["settings", "configuration", "deployment", "troubleshooting"];

    private sealed record Topic(string Id, string Title, int Level, string Own, string Whole, IReadOnlyList<Topic> Subsections);

    private static readonly IReadOnlyList<Topic> Topics = Files.SelectMany(Parse).ToList();

    private static readonly IReadOnlyDictionary<string, Topic> ById = Topics.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);

    public static bool Exists(string topic) => Find(topic) is not null;

    public static string List()
        => "ILD's documentation. Ask for a topic by its id.\n\n"
           + string.Join('\n', Topics.Select(t => $"{new string(' ', (t.Level - 1) * 2)}- {t.Id} — {t.Title}"));

    /// <summary>The section a topic names, or null when there is no such topic or part.</summary>
    public static string? Read(string topic, int part = 1)
    {
        if (Find(topic) is not { } found) return null;

        var whole = found.Whole.Length <= MaxPartLength;
        var parts = Split(whole ? found.Whole : found.Own);
        if (part < 1 || part > parts.Count) return null;

        var answer = new StringBuilder(parts[part - 1]);
        if (parts.Count > 1)
            answer.Append($"\n\nPart {part} of {parts.Count}. Ask for another with `part`.");
        if (!whole && found.Subsections.Count > 0)
            answer.Append("\n\nSubsections, each a topic of its own:\n")
                .AppendJoin('\n', found.Subsections.Select(s => $"- {s.Id} — {s.Title}"));
        return answer.ToString();
    }

    /// <summary>A topic id, or the link form the documentation itself uses (<c>docs/configuration.md#tools</c>).</summary>
    private static Topic? Find(string topic)
        => ById.GetValueOrDefault(LinkPrefixOrExtension().Replace(topic.Trim(), ""));

    private static List<string> Split(string text)
    {
        var parts = new List<string>();
        var part = new StringBuilder();
        foreach (var line in text.Split('\n').SelectMany(l => l.Chunk(MaxPartLength).Select(c => new string(c)).DefaultIfEmpty("")))
        {
            if (part.Length > 0 && part.Length + 1 + line.Length > MaxPartLength)
            {
                parts.Add(part.ToString());
                part.Clear();
            }
            if (part.Length > 0) part.Append('\n');
            part.Append(line);
        }
        parts.Add(part.ToString());
        return parts;
    }

    /// <summary>The anchor GitHub gives a heading, before it numbers repeats.</summary>
    internal static string Slug(string title) => NotInSlug().Replace(title.ToLowerInvariant(), "").Replace(' ', '-');

    private static IEnumerable<Topic> Parse(string file)
    {
        using var stream = typeof(UserDocumentation).Assembly.GetManifestResourceStream($"docs/{file}.md")
            ?? throw new InvalidOperationException($"docs/{file}.md is not built into ILD.Core.");
        using var reader = new StreamReader(stream);
        var lines = reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n');

        var headings = new List<(int Line, int Level, string Title, string Id)>();
        var slugs = new Dictionary<string, int>();
        var inCode = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal)) inCode = !inCode;
            if (inCode || Heading().Match(lines[i]) is not { Success: true } match) continue;

            var level = match.Groups[1].Length;
            var title = match.Groups[2].Value.Replace("`", "").Trim();
            var slug = Slug(title);
            var seen = slugs.GetValueOrDefault(slug);
            slugs[slug] = seen + 1;
            headings.Add((i, level, title, level == 1 ? file : $"{file}#{(seen == 0 ? slug : $"{slug}-{seen}")}"));
        }

        string Text(int from, int to) => string.Join('\n', lines[from..to]).Trim();

        var topics = new Topic[headings.Count];
        for (var i = headings.Count - 1; i >= 0; i--)
        {
            var (line, level, title, id) = headings[i];
            var next = i + 1 < headings.Count ? headings[i + 1].Line : lines.Length;
            var after = headings.FindIndex(i + 1, h => h.Level <= level);
            var end = after < 0 ? lines.Length : headings[after].Line;
            var inside = topics[(i + 1)..(after < 0 ? headings.Count : after)];
            var childLevel = inside.Length == 0 ? 0 : inside.Min(t => t.Level);
            topics[i] = new Topic(id, title, level, Text(line, next), Text(line, end), inside.Where(t => t.Level == childLevel).ToList());
        }
        return topics;
    }

    [GeneratedRegex(@"^(#{1,4}) (.+)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"[^\p{L}\p{N} _-]")]
    private static partial Regex NotInSlug();

    [GeneratedRegex(@"^docs/|\.md(?=#|$)")]
    private static partial Regex LinkPrefixOrExtension();
}
