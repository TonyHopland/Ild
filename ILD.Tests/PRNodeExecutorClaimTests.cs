using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

/// <summary>A PR node whose item is lost, or whose WorkItem server goes away, while the node is at work.</summary>
public sealed class PRNodeExecutorClaimTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeClaims _claims = new();
    private readonly PrNodeBuilder _node = new();
    private readonly List<string> _sent = [];

    /// <summary>What the claim says from the moment the named write has gone out, or for the push while its hook runs.</summary>
    private (string After, ClaimCheck Answer) _change;

    public PRNodeExecutorClaimTests()
    {
        _node.Claims = _claims;
        _node.Runs = PrRunSeed.OverRealWrites(new LoopRunStore(_db.Fresh())).Object;
        _node.Run.WorktreePath = "/worktree";
        _node.Host.WithDirectory("/worktree");
        _node.RepositoryManager.Setup(m => m.GetCommitsAheadCountAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(1);
        _node.RepositoryManager.Setup(m => m.PushAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
            .Returns(async (string _, string _, CancellationToken ct, GitAuthOptions? auth) =>
            {
                ChangeAfter("hook");
                await auth!.BeforePush!(ct);
                Sent("push");
                return (true, null);
            });
        _node.Remote.Setup(r => r.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback(() => Sent("open")).ReturnsAsync(new RemotePrResult(null, PrRunSeed.DefaultPrUrl, RemotePrStatus.Open, null));
        _node.Remote.Setup(r => r.CreatePullRequestCommentAsync(It.IsAny<string>(), "7", It.IsAny<string>()))
            .Returns((string _, string _, string body) =>
            {
                Sent(body.Split('\n')[0]);
                return Task.FromResult(new RemotePrWriteResult(true, "1", null));
            });
    }

    public void Dispose() => _db.Dispose();

    private void Sent(string write)
    {
        _sent.Add(write);
        ChangeAfter(write);
    }

    private void ChangeAfter(string step)
    {
        if (_change.After != step) return;
        _claims.Answer = _change.Answer;
        _change = default;
    }

    private async Task QueueTwoCommentsAsync()
        => await PrRunSeed.SeedAsync(_db, prUrl: null, workItemId: _node.Run.WorkItemId, id: _node.Run.Id, queue: PrCommentQueueJson.Serialize(
        [
            new PrQueuedWrite("w1", PrQueuedWrite.Comment, string.Empty, "first", null, null, DateTime.UtcNow),
            new PrQueuedWrite("w2", PrQueuedWrite.Comment, string.Empty, "second", null, null, DateTime.UtcNow),
        ]));

    [Theory]
    [InlineData("hook", new string[0], 2)]
    [InlineData("push", new[] { "push" }, 2)]
    [InlineData("open", new[] { "push", "open" }, 2)]
    [InlineData("first", new[] { "push", "open", "first" }, 1)]
    public async Task Nothing_more_goes_out_once_the_item_is_lost(string after, string[] sent, int leftOnTheQueue)
    {
        await QueueTwoCommentsAsync();
        _change = (after, FakeClaims.Refused);

        // Cancellation is how the engine tells a node that was stopped from one that failed.
        await Assert.ThrowsAsync<RunLostItemException>(_node.RunAsync);

        Assert.Equal(sent, _sent);
        Assert.Equal(leftOnTheQueue, PrCommentQueueJson.TryParse(PrRunSeed.QueueOf(_db, _node.Run.Id)).Count);
    }

    [Theory]
    [InlineData("hook")]
    [InlineData("push")]
    [InlineData("open")]
    [InlineData("first")]
    public async Task Each_write_waits_for_a_server_that_does_not_answer_and_then_goes_out_once(string after)
    {
        await QueueTwoCommentsAsync();
        _change = (after, FakeClaims.NoAnswer);
        string[]? sentBefore = null;
        // The second time the server is asked it still does not answer.
        _claims.DuringWait = () =>
        {
            sentBefore ??= [.. _sent];
            if (_claims.Waits == 2) _claims.Answer = FakeClaims.Held;
        };

        var outcomes = await _node.RunAsync();

        Assert.Equal(after == "hook" ? null : after, sentBefore!.LastOrDefault());
        Assert.Equal(["push", "open", "first", "second"], _sent);
        Assert.Equal(2, _claims.Waits);
        Assert.IsType<NodeOutcome.WaitingAction>(outcomes[^1]);
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Retrying);
    }

    [Fact]
    public async Task A_run_stopped_while_it_waits_keeps_the_comments_it_did_not_send()
    {
        await QueueTwoCommentsAsync();
        _change = ("first", FakeClaims.NoAnswer);
        _claims.DuringWait = () => throw new OperationCanceledException();

        await Assert.ThrowsAsync<OperationCanceledException>(_node.RunAsync);

        Assert.Equal("w2", Assert.Single(PrCommentQueueJson.TryParse(PrRunSeed.QueueOf(_db, _node.Run.Id))).Id);
    }
}
