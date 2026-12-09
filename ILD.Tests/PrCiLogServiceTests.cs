using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Moq;

namespace ILD.Tests;

/// <summary>
/// The read side of a CI failure: the reason text hands an agent a check id, and
/// this is how it gets from that summary to the actual error without holding any
/// forge credentials.
/// </summary>
public class PrCiLogServiceTests
{
    private const string PrUrl = "https://github.com/team/repo/pull/7";

    private static LoopRun RunWithFailingCheck(string checkId = "67890", string? url = "https://ci/build")
        => new()
        {
            Id = Guid.NewGuid(),
            WorkItemId = "wi-1",
            PrUrl = PrUrl,
            PrSnapshot = PrSnapshotJson.Serialize(new RemotePrSnapshot(
                "t", "b", "open", false, null, null, RemotePrCiStatus.Failed,
                new[] { new RemotePrCheck("build", "failure", url, "tsc: 3 errors", checkId) },
                false, false, Array.Empty<RemotePrConversationEntry>(), DateTime.UtcNow)),
        };

    private static (PrCiLogService Service, Mock<IRemoteProvider> Remote) Build(LoopRun? run)
    {
        var runs = new Mock<ILoopRunStore>();
        runs.Setup(s => s.GetLatestByWorkItemAsync("wi-1")).ReturnsAsync(run);
        var remote = new Mock<IRemoteProvider>();
        return (new PrCiLogService(runs.Object, remote.Object), remote);
    }

    [Fact]
    public async Task Reads_the_window_for_a_check_named_in_the_runs_own_snapshot()
    {
        var (service, remote) = Build(RunWithFailingCheck());
        remote.Setup(r => r.GetCheckLogAsync("https://github.com/team/repo", "67890", 50, 10))
            .ReturnsAsync(new RemoteCiLog(true, "boom", 1, 10, 900, false, null));

        var log = await service.ReadAsync("wi-1", "67890", tailLines: 50, offset: 10);

        Assert.True(log.Available);
        Assert.Equal("boom", log.Text);
        remote.Verify(r => r.GetCheckLogAsync("https://github.com/team/repo", "67890", 50, 10), Times.Once);
    }

    [Fact]
    public async Task Refuses_a_check_id_that_is_not_on_this_work_items_pull_request()
    {
        // The handle is only honoured where it was handed out, so the tool reads
        // the run's own CI and cannot be pointed at another job in the forge.
        var (service, remote) = Build(RunWithFailingCheck());

        var log = await service.ReadAsync("wi-1", "999999", tailLines: 100, offset: 0);

        Assert.False(log.Available);
        Assert.Contains("999999", log.Message);
        remote.Verify(r => r.GetCheckLogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task An_unavailable_log_still_points_at_where_a_human_can_read_it()
    {
        // The provider knows only the id it was handed; the snapshot is what
        // knows the URL, so the fallback is composed here.
        var (service, remote) = Build(RunWithFailingCheck());
        remote.Setup(r => r.GetCheckLogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(RemoteCiLog.Unavailable("No logs available for Forgejo."));

        var log = await service.ReadAsync("wi-1", "67890", tailLines: 100, offset: 0);

        Assert.False(log.Available);
        Assert.Contains("No logs available for Forgejo.", log.Message);
        Assert.Contains("https://ci/build", log.Message);
    }

    [Fact]
    public async Task An_unavailable_log_with_no_url_recorded_says_only_what_it_knows()
    {
        var (service, remote) = Build(RunWithFailingCheck(url: null));
        remote.Setup(r => r.GetCheckLogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(RemoteCiLog.Unavailable("No logs available."));

        var log = await service.ReadAsync("wi-1", "67890", tailLines: 100, offset: 0);

        Assert.Equal("No logs available.", log.Message);
    }

    [Fact]
    public async Task A_work_item_with_no_pull_request_is_told_so()
    {
        var (service, _) = Build(new LoopRun { Id = Guid.NewGuid(), WorkItemId = "wi-1" });

        var log = await service.ReadAsync("wi-1", "67890", tailLines: 100, offset: 0);

        Assert.False(log.Available);
        Assert.Contains("no pull request", log.Message);
    }

    [Fact]
    public async Task A_work_item_with_no_run_at_all_is_an_answer_not_a_crash()
    {
        var (service, _) = Build(null);

        Assert.False((await service.ReadAsync("wi-1", "67890", 100, 0)).Available);
    }

    [Theory]
    [InlineData(0, PrCiLogService.DefaultTailLines)]
    [InlineData(-5, PrCiLogService.DefaultTailLines)]
    [InlineData(50_000, PrCiLogService.MaxTailLines)]
    [InlineData(50, 50)]
    public async Task Clamps_the_window_an_agent_asks_for(int asked, int expected)
    {
        var (service, remote) = Build(RunWithFailingCheck());
        remote.Setup(r => r.GetCheckLogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(new RemoteCiLog(true, "x", 1, 0, 1, false, null));

        await service.ReadAsync("wi-1", "67890", tailLines: asked, offset: -3);

        remote.Verify(r => r.GetCheckLogAsync(It.IsAny<string>(), "67890", expected, 0), Times.Once);
    }

    private static void NoSearchFetch(Mock<IRemoteProvider> remote)
        => remote.Verify(r => r.SearchCheckLogAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<System.Text.RegularExpressions.Regex>(), It.IsAny<int>()), Times.Never);

    [Fact]
    public async Task Search_runs_the_pattern_against_the_provider_for_the_runs_own_check()
    {
        var (service, remote) = Build(RunWithFailingCheck());
        remote.Setup(r => r.SearchCheckLogAsync("https://github.com/team/repo", "67890",
                It.Is<System.Text.RegularExpressions.Regex>(x => x.IsMatch("FAILED test")), 20))
            .ReturnsAsync(new RemoteCiLogSearch(true, [new RemoteCiLogMatch(5, 10, "5: failed")], 1, 0, 15, false, null));

        var result = await service.SearchAsync("wi-1", "67890", "failed", regex: false, context: 500);

        Assert.Single(result.Matches);
    }

    [Fact]
    public async Task Search_treats_a_plain_pattern_literally()
    {
        var (service, remote) = Build(RunWithFailingCheck());
        System.Text.RegularExpressions.Regex? seen = null;
        remote.Setup(r => r.SearchCheckLogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<System.Text.RegularExpressions.Regex>(), It.IsAny<int>()))
            .Callback<string, string, System.Text.RegularExpressions.Regex, int>((_, _, rx, _) => seen = rx)
            .ReturnsAsync(new RemoteCiLogSearch(true, [], 0, 0, 1, false, null));

        await service.SearchAsync("wi-1", "67890", "a.b(", regex: false, context: 3);

        Assert.Matches(seen!, "xx A.B( yy");
        Assert.DoesNotMatch(seen!, "axb(");
    }

    [Fact]
    public async Task Search_refuses_a_check_id_that_is_not_a_failing_check_before_any_fetch()
    {
        var (service, remote) = Build(RunWithFailingCheck());

        var result = await service.SearchAsync("wi-1", "999999", "failed", regex: false, context: 3);

        Assert.False(result.Available);
        Assert.Contains("999999", result.Message);
        NoSearchFetch(remote);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("(unclosed", true)]
    public async Task Search_refuses_an_empty_or_invalid_pattern_with_the_reason(string pattern, bool regex)
    {
        var (service, remote) = Build(RunWithFailingCheck());

        var result = await service.SearchAsync("wi-1", "67890", pattern, regex, context: 3);

        Assert.True(result.Refused);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        NoSearchFetch(remote);
    }

    [Fact]
    public async Task Search_refuses_a_pattern_over_the_length_limit()
    {
        var (service, remote) = Build(RunWithFailingCheck());

        var result = await service.SearchAsync("wi-1", "67890", new string('a', PrCiLogService.MaxPatternChars + 1), regex: false, context: 3);

        Assert.True(result.Refused);
        Assert.Contains("500", result.Message);
        NoSearchFetch(remote);
    }

    [Fact]
    public async Task ReadAround_refuses_a_foreign_check_id_before_any_fetch()
    {
        var (service, remote) = Build(RunWithFailingCheck());

        var log = await service.ReadAroundAsync("wi-1", "999999", 10, 50);

        Assert.False(log.Available);
        remote.Verify(r => r.GetCheckLogAroundAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task ReadAround_reads_the_line_for_the_runs_own_check()
    {
        var (service, remote) = Build(RunWithFailingCheck());
        remote.Setup(r => r.GetCheckLogAroundAsync("https://github.com/team/repo", "67890", 1001, 200))
            .ReturnsAsync(new RemoteCiLog(true, "x", 1, 5, 9000, false, null));

        Assert.True((await service.ReadAroundAsync("wi-1", "67890", 1001, 0)).Available);
    }

    [Fact]
    public async Task Search_points_at_the_check_url_when_the_log_is_unavailable()
    {
        var (service, remote) = Build(RunWithFailingCheck());
        remote.Setup(r => r.SearchCheckLogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<System.Text.RegularExpressions.Regex>(), It.IsAny<int>()))
            .ReturnsAsync(RemoteCiLogSearch.Unavailable("No log."));

        var result = await service.SearchAsync("wi-1", "67890", "failed", regex: false, context: 3);

        Assert.False(result.Available);
        Assert.Contains("https://ci/build", result.Message);
    }
}
