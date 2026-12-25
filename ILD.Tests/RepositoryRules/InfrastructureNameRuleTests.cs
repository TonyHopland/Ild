using System.Text.RegularExpressions;

namespace ILD.Tests.RepositoryRules;

/// <summary>No file names the infrastructure of a deployment: a host is a public service ILD talks about, or an example.</summary>
public sealed partial class InfrastructureNameRuleTests
{
    /// <summary>Public services, each with its subdomains.</summary>
    private static readonly string[] Public =
    [
        "anthropic.com", "azure.com", "blog.google", "chatgpt.com", "claude.ai", "contoso.com", "contoso.visualstudio.com", "github.com", "githubcopilot.com",
        "gitlab.com", "google.com", "googleapis.com", "jdx.dev", "json-schema.org", "keepachangelog.com", "microsoft.com", "mozilla.org",
        "nodejs.org", "npmjs.org", "nuget.org", "openai.com", "opencode.ai", "pkgs.visualstudio.com", "postgresql.org", "rfc-editor.org",
        "run.app", "schemastore.org", "semver.org", "viteplus.dev", "w3.org", "xunit.net", "githubusercontent.com",
    ];

    private static readonly string[] Reserved = ["example", "test", "invalid", "localhost", "example.com", "example.net", "example.org", "local", "svc", "ild"];

    [Fact]
    public void Every_host_in_a_url_is_an_example_or_a_known_public_service()
    {
        var files = RepositoryFiles.ProductionSource()
            .Concat(RepositoryFiles.Under("ILD.Tests", ".cs"))
            .Concat(RepositoryFiles.Under("frontend", ".ts", ".tsx"))
            .Concat(RepositoryFiles.Under("docs", ".md", ".yaml", ".yml"))
            .Concat(RepositoryFiles.Under("example-loops", ".json"))
            .Concat(RepositoryFiles.Under(".", ".md").Where(f => !f.Contains('/')))
            .Concat(["docker-compose.yml", "Dockerfile", ".env.example", "ild.config.json"])
            .Distinct();

        RepositoryFiles.AssertNone(
            files.SelectMany(file => Url().Matches(RepositoryFiles.Read(file)).Select(m => m.Groups[1].Value.TrimEnd('.').ToLowerInvariant()).Where(IsUnknown).Select(host => $"{file}: {host}")),
            "Use a reserved example name (example.com, *.example, *.test, *.invalid), never a real deployment's host. "
            + "A public service ILD really talks about goes in the list in this test:");
    }

    private static bool IsUnknown(string host)
        => host.Contains('.') && !System.Net.IPAddress.TryParse(host, out _)
            && !Reserved.Concat(Public).Any(known => host == known || host.EndsWith("." + known, StringComparison.Ordinal));

    [GeneratedRegex(@"(?:https?|wss?|ssh|tcp)://(?:[^\s/@""'`]+@)?((?>[A-Za-z0-9][A-Za-z0-9.-]*))(?![{<…]|/…)")]
    private static partial Regex Url();
}
