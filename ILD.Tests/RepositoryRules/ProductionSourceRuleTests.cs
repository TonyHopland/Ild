using System.Text.RegularExpressions;

namespace ILD.Tests.RepositoryRules;

/// <summary>What production source may not do, whatever it is for.</summary>
public sealed partial class ProductionSourceRuleTests
{
    [Fact]
    public void Production_code_knows_only_PostgreSQL()
    {
        var code = RepositoryFiles.ProductionSource().SelectMany(file => RepositoryFiles.Read(file).Split('\n')
            .Select((line, i) => (line, at: $"{file}:{i + 1}"))
            .Where(l => ProviderFork().IsMatch(LineComment().Replace(l.line, "")))
            .Select(l => $"{l.at}: {l.line.Trim()}"));
        var packages = RepositoryFiles.ProductionProjects.Select(p => $"{p}/{p}.csproj")
            .Where(p => RepositoryFiles.Read(p).Contains("sqlite", StringComparison.OrdinalIgnoreCase)).Select(p => $"{p}: a SQLite package");

        RepositoryFiles.AssertNone(code.Concat(packages),
            "ILD runs on PostgreSQL only; SQLite exists only in the tests. Make the test side behave like Postgres "
            + "(ILD.Tests/SqlitePostgresSemantics.cs, TestDb, ApiFactory) instead of teaching production code about SQLite or asking which provider it runs on:");
    }

    [Fact]
    public void Analyzer_and_compiler_warnings_are_fixed_rather_than_suppressed()
    {
        string[] allowed = ["ILD.Tests/AgentWritableFilesTests.cs"];
        var source = RepositoryFiles.ProductionSource().Concat(RepositoryFiles.Under("ILD.Tests", ".cs"))
            .Where(f => !f.Contains("/Migrations/", StringComparison.Ordinal) && !f.StartsWith("ILD.Tests/RepositoryRules/", StringComparison.Ordinal));
        var projects = RepositoryFiles.ProductionProjects.Append("ILD.Tests").Select(p => $"{p}/{p}.csproj").Append("Directory.Build.props");

        RepositoryFiles.AssertNone(source.Concat(projects).Except(allowed).Where(f => Suppression().IsMatch(RepositoryFiles.Read(f))),
            "Fix the cause of the warning instead of suppressing it:");
    }

    [GeneratedRegex(@"sqlite|\bIsNpgsql\(|\bDatabase\.(?:ProviderName|IsRelational)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ProviderFork();

    [GeneratedRegex(@"//.*$")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"#pragma warning disable|\[(?:assembly: )?(?:\w+\.)*(?:Unconditional)?SuppressMessage\b|<NoWarn>|#nullable disable")]
    private static partial Regex Suppression();
}
