using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace ILD.Tests;

/// <summary>
/// The permissions redesign moves data between tables. Each migration that does so must run the copy before the drop of
/// what it copies from, or the data is gone: the operations of the migration are read in order (ADR-0047, ADR-0048, ADR-0050).
/// </summary>
public sealed class MigrationOrderTests
{
    private static IReadOnlyList<MigrationOperation> Ops(Migration migration) => migration.UpOperations;

    private static int IndexOfSql(IReadOnlyList<MigrationOperation> ops, string sql) =>
        ops.ToList().FindIndex(o => o is SqlOperation s && s.Sql == sql);

    private static int IndexOfDrop(IReadOnlyList<MigrationOperation> ops, string table) =>
        ops.ToList().FindIndex(o => o is DropTableOperation d && d.Name == table);

    [Fact]
    public void Issue_comment_proposals_are_copied_into_requests_before_their_table_is_dropped()
    {
        var ops = Ops(new ILD.Data.Migrations.AddRequests());

        var copy = IndexOfSql(ops, ILD.Data.Migrations.IssueCommentProposalsToRequests.Sql);
        var create = ops.ToList().FindIndex(o => o is CreateTableOperation { Name: "Requests" });

        Assert.True(create >= 0 && copy > create, "the copy runs once the Requests table exists");
        Assert.True(IndexOfDrop(ops, "IssueCommentProposals") > copy, "the table is dropped after the copy");
    }

    [Theory]
    [InlineData("GlobalVariableProposals")]
    [InlineData("HumanInputProposals")]
    [InlineData("LoopTemplateProposals")]
    public void The_other_proposals_are_copied_into_requests_before_their_tables_are_dropped(string table)
    {
        var ops = Ops(new ILD.Data.Migrations.MoveProposalsToRequests());

        var copy = IndexOfSql(ops, ILD.Data.Migrations.ProposalsToRequests.Sql);

        Assert.True(copy >= 0, "the migration runs the copy");
        Assert.True(IndexOfDrop(ops, table) > copy, $"{table} is dropped after the copy");
        Assert.DoesNotContain(ops.Take(copy), o => o is DropTableOperation or DropColumnOperation);
    }

    [Fact]
    public void The_work_item_servers_edit_proposals_are_copied_into_the_handover_table_before_they_are_dropped()
    {
        var ops = Ops(new ILD.WorkItemServer.Migrations.HandOverEditRequests());

        var copy = IndexOfSql(ops, ILD.WorkItemServer.Migrations.EditRequestsToHandover.Sql);
        var create = ops.ToList().FindIndex(o => o is CreateTableOperation { Name: "EditRequestHandover" });

        Assert.True(create >= 0 && copy > create, "the copy runs once the handover table exists");
        Assert.True(IndexOfDrop(ops, "WorkItemEditProposals") > copy, "the proposals table is dropped after the copy");
    }
}
