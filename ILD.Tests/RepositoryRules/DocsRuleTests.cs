using System.Reflection;
using System.Text.RegularExpressions;
using ILD.Core.Documentation;
using ILD.Tests.Integration;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace ILD.Tests.RepositoryRules;

/// <summary>What the docs name exists: a doc that says otherwise misleads whoever reads it, and nobody notices.</summary>
public sealed partial class DocsRuleTests
{
    [Fact]
    public void Every_relative_link_leads_to_a_file_and_to_a_heading_it_has()
        => RepositoryFiles.AssertNone(RepositoryFiles.Markdown().SelectMany(file => Link().Matches(RepositoryFiles.WithoutCodeBlocks(RepositoryFiles.Read(file)))
            .Select(m => (Path: m.Groups[1].Value, Anchor: m.Groups[2].Value))
            .Where(link => !link.Path.Contains(':') && !link.Path.StartsWith('/'))
            .Where(link =>
            {
                var target = link.Path.Length == 0 ? file : Path.Combine(Path.GetDirectoryName(file)!, link.Path);
                return !RepositoryFiles.Exists(target)
                    || (link.Anchor.Length > 0 && target.EndsWith(".md", StringComparison.Ordinal) && !Anchors(target).Contains(link.Anchor));
            })
            .Select(link => $"{file} -> {link.Path}{(link.Anchor.Length > 0 ? "#" : "")}{link.Anchor}")), "These links lead nowhere:");

    private static HashSet<string> Anchors(string file)
    {
        var seen = new Dictionary<string, int>();
        return Heading().Matches(RepositoryFiles.WithoutCodeBlocks(RepositoryFiles.Read(file))).Select(m =>
        {
            var slug = UserDocumentation.Slug(LinkText().Replace(m.Groups[1].Value, "$1").Replace("`", "").Trim());
            var repeat = seen.GetValueOrDefault(slug);
            seen[slug] = repeat + 1;
            return repeat == 0 ? slug : $"{slug}-{repeat}";
        }).ToHashSet();
    }

    [Fact]
    public void The_adr_index_lists_every_adr_and_says_what_became_of_each_missing_number()
    {
        var index = RepositoryFiles.Read("docs/adr/README.md");
        var files = RepositoryFiles.Under("docs/adr", ".md").Select(f => Path.GetFileName(f)).Where(f => f != "README.md").Order(StringComparer.Ordinal).ToList();
        var numbers = files.Select(f => int.Parse(f[..4])).ToList();

        var problems = files.Where(f => !index.Contains($"(./{f})", StringComparison.Ordinal)).Select(f => $"{f} is not in the index")
            .Concat(numbers.GroupBy(n => n).Where(g => g.Count() > 1).Select(g => $"{g.Key:0000} is used {g.Count()} times"))
            .Concat(Enumerable.Range(1, numbers.Max()).Except(numbers).Where(n => !index.Contains($"- **{n:0000}**", StringComparison.Ordinal))
                .Select(n => $"{n:0000} is missing and not under Removed"));

        RepositoryFiles.AssertNone(problems, "Keep docs/adr/README.md in step with docs/adr:");
    }

    [Fact]
    public void Every_environment_variable_the_docs_name_is_read_somewhere()
    {
        var code = string.Join('\n', RepositoryFiles.ProductionSource()
            .Concat(RepositoryFiles.Under("docker-entrypoint-initdb.d", ".sh", ".sql")).Concat(RepositoryFiles.Under("docs/kubernetes", ".yaml"))
            .Concat(["docker-compose.yml", "Dockerfile", "Dockerfile.WorkItemServer", "entrypoint.sh", "ild.config.json"]).Select(RepositoryFiles.Read));
        var known = Variable().Matches(code).Select(m => m.Value).ToHashSet();

        RepositoryFiles.AssertNone(RepositoryFiles.LivingDocs().Append(".env.example").SelectMany(file => Variable().Matches(RepositoryFiles.Read(file))
            .Select(m => m.Value).Where(name => !known.Contains(name)).Select(name => $"{file}: {name}")),
            "Nothing reads these variables. Remove them from the docs or correct the name:");
    }

    [Fact]
    public void Every_type_and_member_the_docs_name_exists()
    {
        var words = Word().Matches(string.Join('\n', RepositoryFiles.ProductionSource()
            .Concat(RepositoryFiles.Under("ILD.Tests", ".cs"))
            .Concat(RepositoryFiles.Under("frontend", ".ts", ".tsx")).Concat(["Directory.Build.props"])
            .Select(RepositoryFiles.Read))).Select(m => m.Value).ToHashSet();

        RepositoryFiles.AssertNone(RepositoryFiles.LivingDocs().SelectMany(file => Symbol().Matches(RepositoryFiles.WithoutCodeBlocks(RepositoryFiles.Read(file)))
            .Select(m => m.Groups[1].Value).Where(name => !words.Contains(name)).Select(name => $"{file}: {name}")),
            "The code has no such name any more:");
    }

    [Fact]
    public void Every_tool_the_docs_name_is_an_mcp_tool()
    {
        var tools = typeof(ILD.McpServer.Tools.ChatFollowTools).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name).OfType<string>().ToHashSet();
        Assert.True(tools.Count > 50, $"only {tools.Count} tools were found");
        string[] elsewhere = ["run_in_background", "stop_grace_period"];
        var verbs = tools.Select(t => t.Split('_')[0]).ToHashSet();

        RepositoryFiles.AssertNone(RepositoryFiles.LivingDocs().SelectMany(file => Tool().Matches(RepositoryFiles.WithoutCodeBlocks(RepositoryFiles.Read(file)))
            .Select(m => m.Groups[1].Value).Where(name => verbs.Contains(name.Split('_')[0]) && !tools.Contains(name) && !elsewhere.Contains(name)).Select(name => $"{file}: {name}")),
            "ILD has no such MCP tool:");
    }

    [Fact]
    public async Task Every_route_the_docs_name_is_one_the_api_maps()
    {
        await using var factory = new ApiFactory();
        var routes = factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["ANY"]).Select(verb => (verb, path: Shape(e.RoutePattern.RawText!))))
            .ToHashSet();
        Assert.True(routes.Count > 100, $"only {routes.Count} routes were found");

        RepositoryFiles.AssertNone(RepositoryFiles.LivingDocs().SelectMany(file => Route().Matches(RepositoryFiles.Read(file))
            .SelectMany(m => m.Groups["verb"].Value.Split('/').Select(verb => (verb, path: Shape(m.Groups["path"].Value))))
            .Where(route => !routes.Contains(route)).Select(route => $"{file}: {route.verb} {route.path}")),
            "The API maps no such route:");
    }

    [Fact]
    public void The_domain_model_describes_every_node_type()
    {
        var domainModel = RepositoryFiles.Read("docs/domain-model.md");
        RepositoryFiles.AssertNone(Enum.GetNames<ILD.Data.Enums.NodeType>().Where(type => !domainModel.Contains($"| `{type}` ", StringComparison.Ordinal)),
            "Add these to the node types in docs/domain-model.md:");
    }

    [Fact]
    public void The_text_every_agent_loads_stays_small_and_is_loaded()
    {
        const int maxCharacters = 2500;
        var length = RepositoryFiles.Read("AGENTS.md").Length;

        Assert.True(length <= maxCharacters, $"AGENTS.md is {length} characters, over {maxCharacters}. Every agent pays for it on every task: "
            + "make the rule a test in ILD.Tests/RepositoryRules, put a how-to in docs/development.md, or replace a line that matters less.");
        Assert.Equal("@AGENTS.md", RepositoryFiles.Read("CLAUDE.md").Trim());
    }

    private static string Shape(string path) => Parameter().Replace(path.Split('?')[0].Trim('/'), "{}").ToLowerInvariant();

    [GeneratedRegex(@"\]\(([^)#\s]*)(?:#([^)\s]*))?\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"^#{1,6} (.+)$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex LinkText();

    [GeneratedRegex(@"\b(?:ILD|WORKITEM)_[A-Z0-9_]*[A-Z0-9]\b(?![*_])")]
    private static partial Regex Variable();

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex Word();

    [GeneratedRegex(@"`([A-Z][a-z0-9]+(?:[A-Z][A-Za-z0-9]*)+)(?:\(\))?`")]
    private static partial Regex Symbol();

    [GeneratedRegex(@"`([a-z]+(?:_[a-z]+)+)(?:\([^`]*\))?`")]
    private static partial Regex Tool();

    [GeneratedRegex(@"`(?<verb>(?:GET|POST|PUT|DELETE|PATCH)(?:/(?:GET|POST|PUT|DELETE|PATCH))*) (?<path>/api/v1/[^\s`\[]+)")]
    private static partial Regex Route();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex Parameter();
}
