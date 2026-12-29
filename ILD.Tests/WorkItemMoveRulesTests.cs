using System.Text.Json;
using System.Text.Json.Serialization;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;

namespace ILD.Tests;

/// <summary>Where a card can be moved on the taskboard, one row per kind of item.</summary>
public class WorkItemMoveRulesTests
{
    private const RemoteWorkItemStatus Backlog = RemoteWorkItemStatus.Backlog;
    private const RemoteWorkItemStatus WorkQueue = RemoteWorkItemStatus.WorkQueue;
    private const RemoteWorkItemStatus Ready = RemoteWorkItemStatus.Ready;
    private const RemoteWorkItemStatus Running = RemoteWorkItemStatus.Running;
    private const RemoteWorkItemStatus NeedsYou = RemoteWorkItemStatus.HumanFeedback;
    private const RemoteWorkItemStatus Done = RemoteWorkItemStatus.Done;

    public enum Extra { None, LiveRun, NoLoop, RepositoryFull, Blocked, HeldElsewhere }

    /// <summary>The board reads these words, and the API's own enum converter would write them otherwise.</summary>
    [Fact]
    public void The_confirmation_is_sent_in_the_words_the_board_reads()
    {
        var api = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
        var move = new WorkItemMove(Backlog, true, Confirm: WorkItemMoveConfirmation.EndsRun);

        Assert.Contains("\"endsRun\"", JsonSerializer.Serialize(move, api));
        Assert.Contains("\"endsRun\"", JsonSerializer.Serialize(new BoardConfirmationNeeded("no", move), api));
    }

    /// <summary>The columns the item can move to; "!" marks one that asks first.</summary>
    [Theory]
    [InlineData(Backlog, Extra.None, "WorkQueue HumanFeedback Done")]
    [InlineData(Backlog, Extra.NoLoop, "HumanFeedback Done")]
    [InlineData(WorkQueue, Extra.None, "Backlog HumanFeedback Done")]
    [InlineData(Ready, Extra.None, "Backlog Running HumanFeedback Done")]
    [InlineData(Ready, Extra.RepositoryFull, "Backlog Running! HumanFeedback Done")]
    [InlineData(Ready, Extra.Blocked, "Backlog HumanFeedback Done")]
    [InlineData(Running, Extra.LiveRun, "Backlog! Done!")]
    [InlineData(Running, Extra.None, "Backlog HumanFeedback Done")]
    [InlineData(NeedsYou, Extra.LiveRun, "Backlog! Done!")]
    [InlineData(NeedsYou, Extra.None, "Backlog WorkQueue Done")]
    [InlineData(RemoteWorkItemStatus.WaitingForIld, Extra.LiveRun, "Backlog! Done!")]
    [InlineData(Done, Extra.None, "Backlog WorkQueue HumanFeedback")]
    [InlineData(Done, Extra.NoLoop, "Backlog HumanFeedback")]
    [InlineData(NeedsYou, Extra.HeldElsewhere, "")]
    public void A_card_can_move_to(RemoteWorkItemStatus status, Extra extra, string expected)
    {
        var item = new WorkItemView
        {
            Status = status,
            RepositoryParallelismHold = extra == Extra.RepositoryFull ? new(1, 1) : null,
            StartBlock = extra == Extra.Blocked ? new(WorkItemStartBlockKind.MissingLoop, "gone") : null,
            Claim = extra == Extra.HeldElsewhere ? new(new("Gaming PC", null, null, null), IsMine: false, Lapsed: null) : null,
        };

        var moves = WorkItemMoveRules.For(item, extra == Extra.LiveRun ? Guid.NewGuid() : null, canQueue: extra != Extra.NoLoop);

        Assert.Equal(expected, string.Join(' ', moves.Where(m => m.Allowed)
            .OrderBy(m => m.Column)
            .Select(m => $"{m.Column}{(m.Confirm is null ? "" : "!")}")));
        Assert.All(moves.Where(m => !m.Allowed), m => Assert.NotEmpty(m.Reason!));
        if (extra == Extra.HeldElsewhere) Assert.All(moves, m => Assert.Equal("Claimed by Gaming PC", m.Reason));
    }
}
