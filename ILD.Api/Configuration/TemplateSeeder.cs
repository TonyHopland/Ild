using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;

namespace ILD.Api.Configuration;

/// <summary>
/// Seeds the curated example loop templates (see the repo's example-loops/
/// folder) on first run. The JSON files are embedded into this assembly so the
/// seed works regardless of the deployment's working directory.
/// </summary>
public static class TemplateSeeder
{
    /// <summary>Logical-name prefix the example-loops JSON files are embedded under.</summary>
    private const string ResourcePrefix = "ExampleLoops.";

    private static readonly JsonSerializerOptions SeedJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static async Task SeedAsync(ILoopTemplateStore templateStore, ILoopTemplateManager mgr)
    {
        var existing = (await templateStore.GetAllAsync()).ToList();
        if (existing.Count > 0)
        {
            await UpgradeShippedDevelopAsync(existing, mgr, ShippedDevelopFingerprints);
            return;
        }

        foreach (var template in LoadSeedTemplates())
        {
            await mgr.CreateLoopTemplateAsync(
                template.Name,
                template.Description,
                new LoopTemplateGraph(Guid.Empty, template.Nodes, template.Edges),
                template.RecoveryPolicy);
        }
    }

    /// <summary>
    /// Creates every bundled example loop that no live (not archived) template of the same name already covers, and
    /// returns the names it created.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ImportMissingAsync(ILoopTemplateStore templateStore, ILoopTemplateManager mgr)
    {
        var live = (await templateStore.GetAllAsync(take: int.MaxValue)).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var created = new List<string>();
        foreach (var template in LoadSeedTemplates().Where(t => !live.Contains(t.Name)))
        {
            await mgr.CreateLoopTemplateAsync(
                template.Name,
                template.Description,
                new LoopTemplateGraph(Guid.Empty, template.Nodes, template.Edges),
                template.RecoveryPolicy);
            created.Add(template.Name);
        }
        return created;
    }

    /// <summary>
    /// The Develop loop with its "HIL?" and "Approve PR" steps as the releases up to v0.30.0 shipped it, each as
    /// <see cref="Fingerprint"/> of the graph example-loops/Develop.json had at the commit named.
    /// </summary>
    internal static readonly IReadOnlySet<string> ShippedDevelopFingerprints = new HashSet<string>(StringComparer.Ordinal)
    {
        "D1E5DC751AA61A60EB616EDDD445B7284049F93A1DA167AD5B9B726755C79B0E", // 0343fdb7
        "E7F77ED2EA2ADDA89AF176C6A429AC0BD7FEF8975F0E88D6D083680AD33021F5", // 0b2d4afd
        "C505B08FBB831969AF673FE5929A1DDF9A44FEFBCD3845D4ADD8290F174A8911", // 123db7cf
        "19965655685C9726AD9EDBE87E821DA0DC417231770AA954DB96A1D7F2739059", // 241da99a
        "4BF85A3E07F8301A70666284B6AFCE3A6807B01E8DEA8DC58CF68AB51FDEB8D9", // 87c9bc21
        "7893B2E177893F543DFFBCB8BA8B5AA1BA12541B2BA7CE1FA1841CA7DEA6D7E0", // 9619414f
        "0BCD291638EAC51307AEDB59BD0C13BFEFF5CDC8295CD38EDC000E0709E799B5", // e06b052d
    };

    /// <summary>
    /// A "Develop" template whose latest version is exactly one that shipped with the "HIL?" and "Approve PR" steps, which the
    /// Open PR permission replaces, is saved again as the Develop loop now ships. A template the operator changed in any way,
    /// or one that already has the new shape, is left alone.
    /// </summary>
    internal static async Task UpgradeShippedDevelopAsync(
        IReadOnlyList<LoopTemplate> existing, ILoopTemplateManager mgr, IReadOnlySet<string> shipped)
    {
        if (existing.FirstOrDefault(t => t.Name == DevelopName) is not { } develop
            || await mgr.GetLatestGraphAsync(develop.Id) is not { } latest
            || !shipped.Contains(Fingerprint(latest)))
            return;

        var current = LoadSeedTemplates().Single(t => t.Name == DevelopName);
        await mgr.SaveNewVersionAsync(
            develop.Id, develop.Name, develop.Description ?? string.Empty, new LoopTemplateGraph(Guid.Empty, current.Nodes, current.Edges), develop.RecoveryPolicy);
    }

    private const string DevelopName = "Develop";

    /// <summary>
    /// What a graph says, apart from where its boxes sit and the ids it was saved under: its nodes by label, type and
    /// configuration, and its edges by the labels they join.
    /// </summary>
    internal static string Fingerprint(LoopTemplateGraph graph)
    {
        var labels = graph.Nodes.ToDictionary(n => n.Id, n => n.Label);
        var nodes = graph.Nodes
            .Select(n => $"{n.Label}|{n.NodeType}|{Canonical(JsonSerializer.SerializeToNode(n.Config, SeedJsonOptions))}")
            .Order(StringComparer.Ordinal);
        var edges = graph.Edges
            .Select(e => $"{labels.GetValueOrDefault(e.SourceNodeId)}>{labels.GetValueOrDefault(e.TargetNodeId)}|{e.EdgeType}|{e.Name}")
            .Order(StringComparer.Ordinal);
        var text = string.Join('\n', nodes.Concat(["--"]).Concat(edges));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    private static string Canonical(JsonNode? node) => node switch
    {
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{JsonSerializer.Serialize(p.Key)}:{Canonical(p.Value)}")) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical)) + "]",
        null => "null",
        _ => node.ToJsonString(),
    };

    public static async Task SeedWorkItemServerAsync(IAppSettingStore settingStore, IProcessEnvironment? environment = null)
    {
        environment ??= ProcessEnvironment.Current;
        var serverUrl = environment.Get("ILD_INITIAL_WORKITEM_SERVER_URL");
        var apiKey = environment.Get("ILD_INITIAL_WORKITEM_SERVER_API_KEY");
        // WORKITEM_API_KEYS is the server's list, split as ApiKeyOptions.ParseKeys splits it; ILD needs one of them.
        if (string.IsNullOrEmpty(apiKey))
            apiKey = environment.Get("WORKITEM_API_KEYS")?
                .Split([',', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();

        if (string.IsNullOrEmpty(serverUrl) || string.IsNullOrEmpty(apiKey))
            return;

        var existing = await settingStore.GetByKeyAsync(AppSettingKeys.WorkItemServerUrl);
        if (existing != null && !string.IsNullOrEmpty(existing.Value))
            return;

        await settingStore.UpsertAsync(AppSettingKeys.WorkItemServerUrl, serverUrl);
        await settingStore.UpsertAsync(AppSettingKeys.WorkItemServerApiKey, apiKey);
    }

    /// <summary>
    /// Reads every embedded example-loops template, ordered by resource name so
    /// the seed is deterministic.
    /// </summary>
    private static IEnumerable<SeedTemplate> LoadSeedTemplates()
    {
        var assembly = typeof(TemplateSeeder).Assembly;
        var resourceNames = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.Ordinal);

        foreach (var name in resourceNames)
        {
            using var stream = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Seed template resource '{name}' could not be opened.");
            yield return ParseSeedTemplate(stream, name);
        }
    }

    internal static SeedTemplate ParseSeedTemplate(Stream stream, string name)
    {
        if (JsonNode.Parse(stream) is not JsonObject document)
            throw new InvalidOperationException($"Seed template resource '{name}' is not a JSON object.");
        LoopDocumentUpgrader.TryUpgrade(document);
        return document.Deserialize<SeedTemplate>(SeedJsonOptions)
            ?? throw new InvalidOperationException($"Seed template resource '{name}' could not be parsed.");
    }

    /// <summary>
    /// Deserialization shape for the ild-loop-template/v2 export JSON (a v1 file
    /// is upgraded first). The node and edge DTOs already match the file's field
    /// names, so they bind directly.
    /// </summary>
    internal sealed class SeedTemplate
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public RecoveryPolicy RecoveryPolicy { get; set; } = RecoveryPolicy.AutoResume;
        public List<LoopNodeDto> Nodes { get; set; } = new();
        public List<LoopNodeEdgeDto> Edges { get; set; } = new();
    }
}
