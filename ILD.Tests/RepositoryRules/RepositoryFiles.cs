using System.Text.RegularExpressions;

namespace ILD.Tests.RepositoryRules;

/// <summary>The repository's own files, for rules that hold for the source and the docs rather than for a running host.</summary>
internal static partial class RepositoryFiles
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", "dist", "TestResults", "storybook-static", "e2e-artifacts", ".pnpm-store", ".vite-hooks", "worktrees", "data", ".vs", ".vscode",
    };

    public static readonly string[] ProductionProjects = ["ILD.Api", "ILD.Core", "ILD.Data", "ILD.McpServer", "ILD.WorkItemServer"];

    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ILD.sln"))) return dir.FullName;
        throw new InvalidOperationException($"no ILD.sln above {AppContext.BaseDirectory}");
    }

    public static string Read(string relative) => File.ReadAllText(Path.Combine(Root, relative)).ReplaceLineEndings("\n");

    public static bool Exists(string relative) => Path.Exists(Path.Combine(Root, relative));

    /// <summary>Repository-relative paths, with forward slashes, of the files under <paramref name="under"/> with one of the extensions.</summary>
    public static IEnumerable<string> Under(string under, params string[] extensions)
    {
        var pending = new Stack<DirectoryInfo>([new DirectoryInfo(Path.Combine(Root, under))]);
        while (pending.TryPop(out var dir))
        {
            foreach (var child in dir.EnumerateDirectories())
                if (!Skipped.Contains(child.Name) && child.LinkTarget is null) pending.Push(child);
            foreach (var file in dir.EnumerateFiles())
                if (extensions.Contains(file.Extension)) yield return Path.GetRelativePath(Root, file.FullName).Replace('\\', '/');
        }
    }

    public static IEnumerable<string> ProductionSource() => ProductionProjects.SelectMany(project => Under(project, ".cs"));

    /// <summary>The text people and agents read, except the changelog and recorded fixtures, which describe other times.</summary>
    public static IEnumerable<string> Markdown() => Under(".", ".md")
        .Where(file => file != "CHANGELOG.md" && !file.StartsWith("ILD.Tests/", StringComparison.Ordinal));

    /// <summary>The docs that say how ILD is now. An ADR records a decision at its time, so names in it may be gone.</summary>
    public static IEnumerable<string> LivingDocs() => Markdown()
        .Where(file => !file.StartsWith("docs/adr/", StringComparison.Ordinal));

    public static string WithoutCodeBlocks(string markdown) => CodeBlock().Replace(markdown, "");

    public static void AssertNone(IEnumerable<string> violations, string rule)
    {
        var found = violations.Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.True(found.Count == 0, $"{rule}\n  {string.Join("\n  ", found)}");
    }

    [GeneratedRegex(@"^[ \t]*```.*?^[ \t]*```", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex CodeBlock();
}
