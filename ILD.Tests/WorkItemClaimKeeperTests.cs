using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace ILD.Tests;

public sealed class WorkItemClaimKeeperTests : IDisposable
{
    private readonly ManualTimeProvider _time = new();
    private readonly Mock<IWorkItemClaims> _claims = new();
    private readonly Mock<IWorkItemServerClient> _client = new();
    private readonly Mock<IWorkItemNotifier> _notifier = new();
    private readonly ServiceProvider _services;
    private readonly WorkItemClaimKeeper _keeper;
    private WorkItemSchedulerOptions _options = new() { Enabled = true, BaseUrl = "http://server.test" };

    public WorkItemClaimKeeperTests()
    {
        _claims.Setup(c => c.SettleAllAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ClaimSweep(true, []));
        _services = new ServiceCollection().AddSingleton(_client.Object).BuildServiceProvider();
        var options = new Mock<IOptionsMonitor<WorkItemSchedulerOptions>>();
        options.Setup(o => o.CurrentValue).Returns(() => _options);
        _keeper = new WorkItemClaimKeeper(_services.GetRequiredService<IServiceScopeFactory>(), _claims.Object, new Mock<IInstanceIdentity>().Object,
            options.Object, _notifier.Object, _time, NullLogger<WorkItemClaimKeeper>.Instance);
    }

    public void Dispose()
    {
        _keeper.Dispose();
        _services.Dispose();
    }

    [Fact]
    public async Task Beats_every_minute_and_at_once_after_the_machine_slept()
    {
        await TickAfterAsync(TimeSpan.Zero);
        await TickAfterAsync(TimeSpan.FromSeconds(55));
        VerifyBeats(1);

        await TickAfterAsync(TimeSpan.FromSeconds(5));
        VerifyBeats(2);

        await TickAfterAsync(TimeSpan.FromHours(6));
        VerifyBeats(3);
    }

    [Fact]
    public async Task Turns_to_a_new_address_at_once_and_reads_its_changes_from_the_start()
    {
        Changes(after: null, latest: 7);
        await TickAfterAsync(TimeSpan.Zero);
        _options = new WorkItemSchedulerOptions { Enabled = true, BaseUrl = "http://moved.test" };

        await TickAfterAsync(TimeSpan.FromSeconds(5));

        _claims.Verify(c => c.SettleAllAsync(It.Is<WorkItemServerOptions>(o => o.BaseUrl == "http://moved.test"), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.GetChangesAsync(It.Is<WorkItemServerOptions>(o => o.BaseUrl == "http://moved.test"), null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Beats_again_soon_when_the_server_did_not_answer()
    {
        _claims.Setup(c => c.SettleAllAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));

        await TickAfterAsync(TimeSpan.Zero);
        await TickAfterAsync(TimeSpan.FromSeconds(15));

        VerifyBeats(2);
    }

    [Fact]
    public async Task Announces_what_others_changed_and_a_lapse_once()
    {
        var lapse = new RemoteClaimLapse("Gaming PC", null, false, DateTime.UtcNow);
        var waiting = new RemoteWorkItem
        {
            Id = "WI-1", Status = RemoteWorkItemStatus.HumanFeedback, StatusReason = "Approve?", Claim = new RemoteWorkItemClaim { Lapsed = lapse },
        };
        _client.Setup(c => c.GetAsync(It.IsAny<WorkItemServerOptions>(), "WI-1", It.IsAny<CancellationToken>())).ReturnsAsync(waiting);
        Changes(after: null, latest: 7);
        Changes(after: 7, latest: 9, "WI-1", "WI-2");
        Changes(after: 9, latest: 10, "WI-1");

        for (var i = 0; i < 3; i++) await TickAfterAsync(WorkItemClaimKeeper.ChangesInterval);

        _notifier.Verify(n => n.WorkItemStateChangedAsync("WI-1", RemoteWorkItemStatus.HumanFeedback, RemoteWorkItemStatus.HumanFeedback), Times.Exactly(2));
        _notifier.Verify(n => n.HumanFeedbackRequiredAsync("WI-1", "Approve?"), Times.Once);
        _notifier.Verify(n => n.WorkItemDeletedAsync("WI-2", It.IsAny<IReadOnlyList<string>>()), Times.Once);
    }

    [Fact]
    public async Task Announces_a_change_later_when_the_item_could_not_be_read()
    {
        _client.SetupSequence(c => c.GetAsync(It.IsAny<WorkItemServerOptions>(), "WI-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException())
            .ReturnsAsync(new RemoteWorkItem { Id = "WI-1", Status = RemoteWorkItemStatus.Running });
        Changes(after: null, latest: 7);
        Changes(after: 7, latest: 9, "WI-1");

        for (var i = 0; i < 3; i++) await TickAfterAsync(WorkItemClaimKeeper.ChangesInterval);

        _notifier.Verify(n => n.WorkItemStateChangedAsync("WI-1", RemoteWorkItemStatus.Running, RemoteWorkItemStatus.Running), Times.Once);
    }

    private Task TickAfterAsync(TimeSpan by)
    {
        _time.Advance(by);
        return _keeper.TickAsync(TestContext.Current.CancellationToken);
    }

    private void Changes(long? after, long latest, params string[] ids)
        => _client.Setup(c => c.GetChangesAsync(It.IsAny<WorkItemServerOptions>(), after, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteWorkItemChanges { Latest = latest, Ids = ids });

    private void VerifyBeats(int times)
        => _claims.Verify(c => c.SettleAllAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(times));
}
