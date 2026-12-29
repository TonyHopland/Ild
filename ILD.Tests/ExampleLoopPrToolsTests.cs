using System.Text.Json;

namespace ILD.Tests;

/// <summary>
/// The loops under <c>example-loops/</c> are what a fresh install gets
/// (`TemplateSeeder` embeds and seeds them), so a change to what a PR node does
/// reaches every new user through these files or not at all.
/// </summary>
public class ExampleLoopPrToolsTests
{
    private static readonly string[] LoopFiles =
    {
        "Develop.json",
        "Prototype.json",
        "Ask.json",
        "Review.json",
    };

    private static JsonDocument Loop(string name)
        => JsonDocument.Parse(RepositoryFiles.ReadAllText(Path.Combine("example-loops", name)));

    private static string Prompt(JsonElement config)
        => config.TryGetProperty("prompt", out var p) ? p.GetString() ?? string.Empty : string.Empty;

    private static IEnumerable<(string Loop, string Label, JsonElement Config)> Nodes()
    {
        foreach (var file in LoopFiles)
        {
            using var doc = Loop(file);
            if (!doc.RootElement.TryGetProperty("nodes", out var nodes)) continue;
            foreach (var node in nodes.EnumerateArray())
            {
                var label = node.TryGetProperty("label", out var l) ? l.GetString() ?? "?" : "?";
                if (node.TryGetProperty("config", out var config))
                    yield return (file, label, config.Clone());
            }
        }
    }

    [Fact]
    public void The_briefs_that_answer_pull_request_feedback_say_how_to_read_it()
    {
        // A prompt that says "inspect the PR" and stops leaves the agent with
        // the rendered review, which is exactly the thing that omits findings.
        // The brief of the PR-handling agent is where its tools are named.
        var briefs = Nodes()
            .Where(n => n.Label is "Develop Brief" or "Prototype Brief")
            .Select(n => (n.Loop, n.Label, Prompt: Prompt(n.Config)))
            .ToArray();

        Assert.Equal(2, briefs.Length);
        foreach (var (file, label, prompt) in briefs)
        {
            Assert.True(
                prompt.Contains("get_pr_review", StringComparison.Ordinal),
                $"{file}: node '{label}' never tells the agent how to read the review.");
            Assert.True(
                prompt.Contains("reply_to_pr_review_comment", StringComparison.Ordinal),
                $"{file}: node '{label}' never tells the agent how to answer a finding where it was raised.");
        }
    }

    [Fact]
    public void A_pr_description_that_is_not_saved_is_asked_for_once_more_and_then_of_a_person()
    {
        using var doc = Loop("Develop.json");
        var nodes = doc.RootElement.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);
        var edges = doc.RootElement.GetProperty("edges").EnumerateArray().ToList();
        JsonElement Labelled(string label) => nodes.Values.Single(n => n.GetProperty("label").GetString() == label);
        JsonElement Next(JsonElement from, string edge) => nodes[edges.Single(e =>
            e.GetProperty("sourceNodeId").GetString() == from.GetProperty("id").GetString()
            && ((e.TryGetProperty("name", out var name) ? name.GetString() : null) ?? e.GetProperty("edgeType").GetString()) == edge).GetProperty("targetNodeId").GetString()!];
        string? Assigned(JsonElement setVariable, string name) => setVariable.GetProperty("config").GetProperty("assignments").EnumerateArray()
            .Where(a => a.GetProperty("name").GetString() == name).Select(a => a.GetProperty("value").GetString()).SingleOrDefault();

        var retried = Next(Labelled("Summary Saved?"), "missing");
        var mark = Next(retried, "first");
        var person = Next(retried, "retried");

        Assert.Equal("", Assigned(Labelled("Clear Summary"), "summaryRetried"));
        Assert.Equal("{{Var.summaryRetried}}", retried.GetProperty("config").GetProperty("cases")[0].GetProperty("subject").GetString());
        Assert.Equal("yes", Assigned(mark, "summaryRetried"));
        Assert.Equal("Summarize Brief", Next(mark, "OnSuccess").GetProperty("label").GetString());
        Assert.Equal("Human", person.GetProperty("type").GetString());
        var save = Next(person, "Answer");
        Assert.Equal("{{Node.Input}}", Assigned(save, "pr_description"));
        Assert.Equal("Pull Request", Next(save, "OnSuccess").GetProperty("label").GetString());

        // A person who would rather the agent wrote it again sends it back to start over.
        Assert.Equal("Clear Summary", Next(person, "try_again").GetProperty("label").GetString());
        Assert.Contains(person.GetProperty("config").GetProperty("outputs").EnumerateArray(), o => o.GetProperty("name").GetString() == "try_again");

    }

    [Fact]
    public void A_pull_request_step_that_fails_shows_its_error_to_a_person_who_can_shorten_the_description_and_retry()
    {
        using var doc = Loop("Develop.json");
        var nodes = doc.RootElement.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);
        var edges = doc.RootElement.GetProperty("edges").EnumerateArray().ToList();
        JsonElement Labelled(string label) => nodes.Values.Single(n => n.GetProperty("label").GetString() == label);
        JsonElement Next(JsonElement from, string edge) => nodes[edges.Single(e =>
            e.GetProperty("sourceNodeId").GetString() == from.GetProperty("id").GetString()
            && ((e.TryGetProperty("name", out var name) ? name.GetString() : null) ?? e.GetProperty("edgeType").GetString()) == edge).GetProperty("targetNodeId").GetString()!];

        var failed = Next(Labelled("Pull Request"), "OnFailure");

        Assert.Equal("Human", failed.GetProperty("type").GetString());
        Assert.Contains("{{Node.Input}}", Prompt(failed.GetProperty("config")));
        Assert.Equal("Save PR Description", Next(failed, "Answer").GetProperty("label").GetString());
        Assert.Equal("Pull Request", Next(failed, "try_again").GetProperty("label").GetString());
        Assert.DoesNotContain(nodes.Values, n => n.GetProperty("label").GetString() == "Plan Too Long");
    }

    [Fact]
    public void Every_step_that_does_work_is_told_to_append_its_problems_and_nothing_empties_them()
    {
        var briefs = new[] { "Plan Brief", "Develop Brief", "Develop Retry Brief", "Review Brief", "Triage Brief", "Summarize Brief" };
        var develop = Nodes().Where(n => n.Loop == "Develop.json").ToList();

        foreach (var label in briefs)
        {
            var prompt = Prompt(develop.Single(n => n.Label == label).Config);
            Assert.True(prompt.Contains("append_loop_variable", StringComparison.Ordinal) && prompt.Contains("`problems`", StringComparison.Ordinal),
                $"'{label}' does not tell the agent to append to problems.");
        }

        Assert.DoesNotContain(develop.SelectMany(n => n.Config.TryGetProperty("assignments", out var a) ? a.EnumerateArray() : []),
            a => string.Equals(a.GetProperty("name").GetString(), "problems", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_retro_gets_the_problems_and_may_ask_for_a_work_item_to_fix_one()
    {
        var retro = Prompt(Nodes().Single(n => n.Loop == "Develop.json" && n.Label == "Retro Brief").Config);

        Assert.Contains("{{Var.problems}}", retro);
        Assert.Contains("Nothing between the markers means no step reported a problem", retro);
        Assert.Contains("create_workitem", retro);
        Assert.Contains("RETRO_ASK", retro);
    }

    [Fact]
    public void The_Develop_loop_no_longer_speaks_of_a_length_limit_on_variables()
    {
        Assert.DoesNotContain("8192", RepositoryFiles.ReadAllText(Path.Combine("example-loops", "Develop.json")));
    }

    [Theory]
    [InlineData("Develop.json")]
    [InlineData("Prototype.json")]
    [InlineData("Ask.json")]
    [InlineData("Review.json")]
    public void Shipped_loops_hold_nothing_specific_to_an_instance(string file)
    {
        // The loops go to every install: no email address, host or absolute path.
        var text = RepositoryFiles.ReadAllText(Path.Combine("example-loops", file));

        Assert.DoesNotMatch(@"[\w.+-]+@[\w-]+\.[\w.-]+", text);
        Assert.DoesNotMatch(@"https?://", text);
        Assert.DoesNotMatch(@"(?<![\w.>])/(home|Users|root|tmp|var|etc|mnt|data|worktrees)/", text);
        Assert.DoesNotMatch(@"\b[A-Za-z]:\\\\", text);
    }

    /// <summary>The most room a node takes in the editor, measured from its position.</summary>
    private const int NodeWidth = 170, NodeHeight = 70;

    /// <summary>The size of a collapsed group's box (COLLAPSED_GROUP_SIZE in the editor).</summary>
    private const int BoxWidth = 240, BoxHeight = 108;

    [Theory]
    [InlineData("Develop.json")]
    [InlineData("Prototype.json")]
    [InlineData("Ask.json")]
    [InlineData("Review.json")]
    public void No_two_nodes_or_collapsed_boxes_of_a_shipped_loop_overlap(string file)
    {
        using var doc = Loop(file);
        // A collapsed group is one box standing where its members were, so the
        // loop is laid out around the boxes. Its members are never shown beside
        // another group's, and opening a group makes room around it; what must
        // hold is that the members of one group, and the nodes in none, are apart.
        var placed = doc.RootElement.GetProperty("nodes").EnumerateArray()
            .Select(n => (
                Label: n.GetProperty("label").GetString()!,
                Group: n.GetProperty("config").TryGetProperty("__group", out var g) ? g.GetProperty("id").GetString() : null,
                Collapsed: n.GetProperty("config").TryGetProperty("__group", out var c) && c.GetProperty("collapsed").GetBoolean(),
                Pos: n.GetProperty("config").GetProperty("__pos")))
            .Select(n => (n.Label, n.Group, n.Collapsed, X: n.Pos.GetProperty("x").GetDouble(), Y: n.Pos.GetProperty("y").GetDouble()))
            .ToList();

        var overlapping = placed.SelectMany((a, i) => placed.Skip(i + 1)
                .Where(b => a.Group == b.Group)
                .Where(b => Math.Abs(a.X - b.X) < NodeWidth && Math.Abs(a.Y - b.Y) < NodeHeight)
                .Select(b => $"{a.Label} and {b.Label}"))
            .ToList();

        Assert.Empty(overlapping);

        // What is drawn while groups are collapsed: one box per collapsed group,
        // centred on its members, beside the nodes that are in no group.
        var shown = placed.Where(n => n.Group is null)
            .Select(n => (Name: n.Label, Left: n.X, Top: n.Y, Right: n.X + NodeWidth, Bottom: n.Y + NodeHeight))
            .Concat(placed.Where(n => n.Group is not null && n.Collapsed).GroupBy(n => n.Group).Select(members =>
            {
                var left = members.Min(m => m.X);
                var top = members.Min(m => m.Y);
                var centreX = (left + members.Max(m => m.X + NodeWidth)) / 2;
                var centreY = (top + members.Max(m => m.Y + NodeHeight)) / 2;
                return (Name: $"group {members.Key}", Left: centreX - BoxWidth / 2, Top: centreY - BoxHeight / 2,
                    Right: centreX + BoxWidth / 2, Bottom: centreY + BoxHeight / 2);
            }))
            .ToList();

        var colliding = shown.SelectMany((a, i) => shown.Skip(i + 1)
                .Where(b => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom)
                .Select(b => $"{a.Name} and {b.Name}"))
            .ToList();

        Assert.Empty(colliding);
    }

    [Fact]
    public void Every_shipped_loop_is_still_readable_json_with_nodes()
    {
        foreach (var file in LoopFiles)
        {
            using var doc = Loop(file);
            Assert.True(doc.RootElement.TryGetProperty("nodes", out var nodes), $"{file} has no nodes");
            Assert.NotEmpty(nodes.EnumerateArray());
        }
    }
}
