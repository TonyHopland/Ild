using ILD.McpServer;
using ModelContextProtocol.Protocol;

namespace ILD.Tests;

public class OperatorInstructionsTests
{
    private static readonly string[] Names =
        ["create_workitem", "update_workitem", "comment_on_pr", "reply_to_pr_review_comment", "comment_on_issue", "get_workitem"];

    private static List<Tool> Tools() => Names.Select(n => new Tool { Name = n, Description = "ILD's own." }).ToList();

    [Fact]
    public void A_text_is_added_to_its_own_tools_and_no_others_and_leaves_the_servers_instances_alone()
    {
        var served = Tools();
        var listed = served.ToList();

        new OperatorInstructions(Comment: "Be brief.").AddTo(listed);

        Assert.Equal(
            ["comment_on_pr", "reply_to_pr_review_comment", "comment_on_issue"],
            listed.Where(t => t.Description != "ILD's own.").Select(t => t.Name));
        Assert.Equal($"ILD's own.\n\n{OperatorInstructions.Label}\nBe brief.", listed[2].Description);
        Assert.All(served, t => Assert.Equal("ILD's own.", t.Description));
    }

    [Fact]
    public void An_empty_text_changes_nothing()
    {
        var served = Tools();
        var listed = served.ToList();

        new OperatorInstructions("", " ", null).AddTo(listed);

        Assert.Equal(served, listed);
    }
}
