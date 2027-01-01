using ILD.Api.Configuration;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Data;
using ILD.Data.DTOs;

namespace ILD.Tests;

public class TemplateSeederTests
{
    [Theory]
    [InlineData(null, "first-key")]
    [InlineData("explicit,as-is", "explicit,as-is")]
    public async Task The_WorkItem_Server_is_seeded_with_one_key_of_the_list_unless_one_is_set(string? explicitKey, string expected)
    {
        using var db = new TestDb();
        var environment = new TestProcessEnvironment
        {
            { "ILD_INITIAL_WORKITEM_SERVER_URL", "http://workitems.example" },
            { "ILD_INITIAL_WORKITEM_SERVER_API_KEY", explicitKey },
            { "WORKITEM_API_KEYS", " first-key, second-key" },
        };

        await TemplateSeeder.SeedWorkItemServerAsync(db.Settings, environment);

        Assert.Equal(expected, (await db.Settings.GetByKeyAsync(AppSettingKeys.WorkItemServerApiKey, TestContext.Current.CancellationToken))?.Value);
    }

    [Fact]
    public async Task SeedAsync_seeds_the_example_loops()
    {
        using var db = new TestDb();
        var mgr = new LoopTemplateManager(db.LoopTemplates);

        await TemplateSeeder.SeedAsync(db.LoopTemplates, mgr);

        var templates = (await db.LoopTemplates.GetAllAsync()).ToList();
        var names = templates.Select(t => t.Name).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "Ask", "Develop", "Prototype", "Review" }, names);
        Assert.DoesNotContain("AI-Assisted Feature", names);
    }

    [Fact]
    public async Task SeedAsync_carries_recovery_policy_and_pr_wiring_from_the_json()
    {
        using var db = new TestDb();
        var mgr = new LoopTemplateManager(db.LoopTemplates);

        await TemplateSeeder.SeedAsync(db.LoopTemplates, mgr);

        var develop = (await db.LoopTemplates.GetAllAsync()).Single(t => t.Name == "Develop");
        Assert.Equal(RecoveryPolicy.AutoResume, develop.RecoveryPolicy);

        var graph = await mgr.GetVersionGraphAsync(develop.Id, 1);
        Assert.NotNull(graph);

        var pr = graph!.Nodes.Single(n => n.NodeType == "PR");
        var sendBackBrief = graph.Nodes.Single(n => n.Label == "Send Back Brief");
        var retroBrief = graph.Nodes.Single(n => n.Label == "Retro Brief");

        // The summary goes straight to the pull request: whether a person approves it first is the Open PR permission.
        var summarySaved = graph.Nodes.Single(n => n.Label == "Summary Saved?");
        Assert.Contains(graph.Edges, e => e.SourceNodeId == summarySaved.Id && e.TargetNodeId == pr.Id && e.Name == "saved");
        Assert.DoesNotContain(graph.Nodes, n => n.Label is "HIL?" or "Approve PR");

        // The human's send_back button reaches the developer, saving what they sent for the reviewer on the way.
        var saveSendBack = graph.Nodes.Single(n => n.Label == "Save Send Back");
        Assert.Contains(graph.Edges, e =>
            e.SourceNodeId == pr.Id
            && e.TargetNodeId == saveSendBack.Id
            && e.EdgeType == "Custom"
            && e.Name == "send_back");
        Assert.Contains(graph.Edges, e =>
            e.SourceNodeId == saveSendBack.Id
            && e.TargetNodeId == sendBackBrief.Id
            && e.EdgeType == "OnSuccess");

        // A merged PR must reach the retro — without it the run would park forever (no fallback).
        Assert.Contains(graph.Edges, e =>
            e.SourceNodeId == pr.Id
            && e.TargetNodeId == retroBrief.Id
            && e.EdgeType == "Custom"
            && e.Name == "on_merged");

        Assert.Contains(graph.Edges, e =>
            e.SourceNodeId == pr.Id
            && e.TargetNodeId == retroBrief.Id
            && e.EdgeType == "OnSuccess");

        // A PR-node failure must not loop back into the implementation session: a person sees it first.
        var onFailure = Assert.Single(graph.Edges, e => e.SourceNodeId == pr.Id && e.EdgeType == "OnFailure");
        Assert.Equal("Human", graph.Nodes.Single(n => n.Id == onFailure.TargetNodeId).NodeType);
    }

    [Fact]
    public async Task SeedAsync_runs_the_checks_between_the_developer_and_the_reviewer()
    {
        using var db = new TestDb();
        var mgr = new LoopTemplateManager(db.LoopTemplates);
        await TemplateSeeder.SeedAsync(db.LoopTemplates, mgr);
        var develop = (await db.LoopTemplates.GetAllAsync()).Single(t => t.Name == "Develop");
        var graph = (await mgr.GetVersionGraphAsync(develop.Id, 1))!;

        var developer = graph.Nodes.Single(n => n.Label == "Develop");
        var saved = graph.Nodes.Single(n => n.Label == "Dev Summary Saved?");
        var askAgain = graph.Nodes.Single(n => n.Label == "Dev Summary Brief");
        var clear = graph.Nodes.Single(n => n.Label == "Clear Dev Summary");
        var save = graph.Nodes.Single(n => n.Label == "Save Dev Summary");
        var check = graph.Nodes.Single(n => n.NodeType == "Check");
        var reviewBrief = graph.Nodes.Single(n => n.Label == "Review Brief");
        var failureBrief = graph.Nodes.Single(n => n.Label == "Check Failure Brief");

        // The developer saves its summary in a variable; one that did not is sent back to save it.
        Assert.Contains(graph.Edges, e => e.SourceNodeId == developer.Id && e.TargetNodeId == saved.Id && e.Name == "ready");
        Assert.Contains(graph.Edges, e => e.SourceNodeId == saved.Id && e.TargetNodeId == save.Id && e.Name == "saved");
        Assert.Contains(graph.Edges, e => e.SourceNodeId == saved.Id && e.TargetNodeId == askAgain.Id && e.Name == "missing");
        Assert.Contains(graph.Edges, e => e.SourceNodeId == askAgain.Id && e.TargetNodeId == developer.Id);
        Assert.Contains(graph.Edges, e => e.SourceNodeId == save.Id && e.TargetNodeId == check.Id && e.EdgeType == "OnSuccess");
        Assert.Contains(graph.Edges, e => e.SourceNodeId == check.Id && e.TargetNodeId == reviewBrief.Id && e.EdgeType == "OnSuccess");
        Assert.Contains(graph.Edges, e => e.SourceNodeId == check.Id && e.TargetNodeId == failureBrief.Id && e.EdgeType == "OnFailure");
        Assert.Contains(graph.Edges, e => e.SourceNodeId == failureBrief.Id && e.TargetNodeId == clear.Id);
        Assert.Contains(graph.Edges, e => e.SourceNodeId == clear.Id && e.TargetNodeId == developer.Id);

        // The check node's output replaces the developer's summary as the reviewer's input, so the summary is kept in a variable.
        var prompt = reviewBrief.Config["prompt"]!.ToString()!;
        Assert.Contains("{{Var.devSummary}}", prompt);
        Assert.DoesNotContain("{{Node.Input}}", prompt);
        Assert.Contains("{{Checks.Summary}}", prompt);
    }
    [Fact]
    public async Task SeedAsync_is_a_no_op_when_templates_already_exist()
    {
        using var db = new TestDb();
        var mgr = new LoopTemplateManager(db.LoopTemplates);

        await TemplateSeeder.SeedAsync(db.LoopTemplates, mgr);
        var firstCount = (await db.LoopTemplates.GetAllAsync()).Count();

        await TemplateSeeder.SeedAsync(db.LoopTemplates, mgr);
        var secondCount = (await db.LoopTemplates.GetAllAsync()).Count();

        Assert.Equal(firstCount, secondCount);
    }

    [Theory]
    [InlineData("Develop.json")]
    [InlineData("Prototype.json")]
    [InlineData("Ask.json")]
    [InlineData("Review.json")]
    public void Example_loop_is_a_v2_document_the_upgrader_has_nothing_left_to_add_to(string file)
    {
        // The example loops are the seed templates: a name they route by but do not
        // declare would be refused at seed time or lost from the editor.
        var original = JsonNode.Parse(RepositoryFiles.ReadAllText(Path.Combine("example-loops", file)))!.AsObject();
        Assert.Equal("ild-loop-template/v2", (string)original["$schema"]!);

        var asV1 = original.DeepClone().AsObject();
        asV1["$schema"] = "ild-loop-template/v1";
        var reupgraded = JsonNode.Parse(LoopDocumentUpgrader.Upgrade(asV1.ToJsonString()))!.AsObject();

        foreach (var node in original["nodes"]!.AsArray())
        {
            var config = node!["config"]!.AsObject();
            Assert.False(config.ContainsKey("customEdges"), $"{file}: node '{node["label"]}' still sets customEdges");
            var again = reupgraded["nodes"]!.AsArray().Single(n => (string)n!["id"]! == (string)node["id"]!)!["config"];
            Assert.True(JsonNode.DeepEquals(config, again),
                $"{file}: node '{node["label"]}' is missing outputs: {config.ToJsonString()} vs {again!.ToJsonString()}");
        }
    }

    private static async Task<(LoopTemplateManager Manager, ILD.Data.Entities.LoopTemplate Template)> SavedOldShapeAsync(TestDb db, string firstStepLabel = "Old first step")
    {
        var seeded = new LoopTemplateManager(db.LoopTemplates);
        await TemplateSeeder.SeedAsync(db.LoopTemplates, seeded);
        var develop = (await db.LoopTemplates.GetAllAsync()).Single(t => t.Name == "Develop");
        var graph = (await seeded.GetLatestGraphAsync(develop.Id))!;
        graph.Nodes.First(n => n.Label == "Summary Saved?").Label = firstStepLabel;
        await seeded.SaveNewVersionAsync(develop.Id, develop.Name, develop.Description ?? string.Empty, graph, develop.RecoveryPolicy);
        return (seeded, develop);
    }

    [Fact]
    public async Task A_Develop_template_that_is_exactly_a_shipped_one_with_the_old_steps_gets_the_new_shape_as_its_next_version()
    {
        using var db = new TestDb();
        var (mgr, template) = await SavedOldShapeAsync(db);
        var shipped = new HashSet<string> { TemplateSeeder.Fingerprint((await mgr.GetLatestGraphAsync(template.Id))!) };

        await TemplateSeeder.UpgradeShippedDevelopAsync([template], mgr, shipped);

        var versions = (await mgr.GetVersionsAsync(template.Id)).OrderBy(v => v.VersionNumber).ToList();
        Assert.Equal([1, 2, 3], versions.Select(v => v.VersionNumber));
        Assert.Contains((await mgr.GetVersionGraphAsync(template.Id, 2))!.Nodes, n => n.Label == "Old first step");
        var upgraded = (await mgr.GetLatestGraphAsync(template.Id))!;
        Assert.DoesNotContain(upgraded.Nodes, n => n.Label == "Old first step");
        Assert.Contains(upgraded.Nodes, n => n.Label == "Summary Saved?");
    }

    [Fact]
    public async Task A_Develop_template_the_operator_changed_is_left_alone()
    {
        using var db = new TestDb();
        var (mgr, template) = await SavedOldShapeAsync(db);
        var shipped = new HashSet<string> { TemplateSeeder.Fingerprint((await mgr.GetLatestGraphAsync(template.Id))!) };
        var edited = (await mgr.GetLatestGraphAsync(template.Id))!;
        edited.Nodes[0].Label += " edited";
        await mgr.SaveNewVersionAsync(template.Id, "Develop", "mine", edited, template.RecoveryPolicy);

        await TemplateSeeder.UpgradeShippedDevelopAsync([template], mgr, shipped);

        Assert.Equal([1, 2, 3], (await mgr.GetVersionsAsync(template.Id)).Select(v => v.VersionNumber).Order());
    }

    [Fact]
    public async Task A_Develop_template_already_in_the_new_shape_is_not_saved_again()
    {
        using var db = new TestDb();
        var mgr = new LoopTemplateManager(db.LoopTemplates);
        await TemplateSeeder.SeedAsync(db.LoopTemplates, mgr);

        await TemplateSeeder.SeedAsync(db.LoopTemplates, mgr);

        var develop = (await db.LoopTemplates.GetAllAsync()).Single(t => t.Name == "Develop");
        Assert.Single(await mgr.GetVersionsAsync(develop.Id));
        Assert.DoesNotContain(TemplateSeeder.Fingerprint((await mgr.GetLatestGraphAsync(develop.Id))!), TemplateSeeder.ShippedDevelopFingerprints);
    }

    [Fact]
    public async Task The_Develop_loop_of_the_last_release_is_one_of_the_shipped_fingerprints_and_is_upgraded()
    {
        using var db = new TestDb();
        var mgr = new LoopTemplateManager(db.LoopTemplates);
        await using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "develop-0.30.0.json"));
        var shipped = TemplateSeeder.ParseSeedTemplate(file, "develop-0.30.0.json");
        await mgr.CreateLoopTemplateAsync(shipped.Name, shipped.Description,
            new LoopTemplateGraph(Guid.Empty, shipped.Nodes, shipped.Edges), shipped.RecoveryPolicy);
        var template = (await db.LoopTemplates.GetAllAsync()).Single();
        Assert.Contains((await mgr.GetLatestGraphAsync(template.Id))!.Nodes, n => n.Label == "Approve PR");

        await TemplateSeeder.SeedAsync(db.LoopTemplates, mgr);

        Assert.Equal([1, 2], (await mgr.GetVersionsAsync(template.Id)).Select(v => v.VersionNumber).Order());
        Assert.DoesNotContain((await mgr.GetLatestGraphAsync(template.Id))!.Nodes, n => n.Label is "Approve PR" or "HIL?");
    }
}
