using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using Xunit;

namespace ILD.Tests;

public class PrAuthorReviewTests
{
    private static RemotePrSnapshot Snapshot(params RemotePrConversationEntry[] conversation)
        => new(null, null, "open", false, null, null, RemotePrCiStatus.Passed, Array.Empty<RemotePrCheck>(), false, true, conversation, DateTime.UtcNow);

    private static RemotePrConversationEntry Review(string author, DateTime at)
        => new("review", author, "", at, "CHANGES_REQUESTED");

    [Fact]
    public void A_review_time_with_an_offset_comes_back_as_the_same_instant_in_utc()
    {
        var at = new DateTimeOffset(2026, 1, 2, 10, 0, 0, TimeSpan.FromHours(1)).LocalDateTime; // what a JSON time with an offset is read as
        var counted = PrAuthor.NewChangesRequestedByPerson(Snapshot(Review("a-reviewer", at)), null);

        Assert.Equal(DateTimeKind.Utc, counted!.Value.Kind);
        Assert.Equal(new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc), counted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_bot_review_does_not_hide_a_persons_review_in_either_order(bool botIsNewer)
    {
        var early = new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc);
        var late = early.AddHours(1);
        var person = botIsNewer ? early : late;
        var bot = botIsNewer ? late : early;

        var counted = PrAuthor.NewChangesRequestedByPerson(Snapshot(Review("a-reviewer", person), Review("copilot-swe-agent", bot)), null);

        Assert.Equal(person, counted);
    }

    [Fact]
    public void A_review_already_counted_is_not_counted_again()
    {
        var at = new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc);

        Assert.Null(PrAuthor.NewChangesRequestedByPerson(Snapshot(Review("a-reviewer", at)), at));
    }
}
