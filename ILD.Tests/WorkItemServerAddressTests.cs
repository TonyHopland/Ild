using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;

namespace ILD.Tests;

public sealed class WorkItemServerAddressTests
{
    private const string Old = "http://old.test";
    private const string New = "http://new.test";

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task With_a_live_run_the_address_changes_only_to_the_server_the_run_is_on_and_is_then_used_at_once(bool sameServer, bool accepted)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestDb();
        var here = Guid.NewGuid();
        var store = new AppSettingStore(db.Context);
        await store.UpsertAsync(AppSettingKeys.WorkItemServerUrl, Old, ct);
        await store.UpsertAsync(AppSettingKeys.WorkItemServerId, here.ToString(), ct);
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        db.Context.AddRange(template, version,
            new LoopRun { Id = Guid.NewGuid(), WorkItemId = "WI-1", LoopTemplateVersionId = version.Id, Status = LoopRunStatus.Running, ServerId = here });
        db.Context.SaveChanges();
        var server = new Mock<IWorkItemServerClient>();
        server.Setup(s => s.HeartbeatAsync(It.Is<WorkItemServerOptions>(o => o.BaseUrl == New), It.IsAny<IReadOnlyList<RemoteHeldItem>>(),
                It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteHeartbeatResponse { ServerId = sameServer ? here : Guid.NewGuid() });
        var options = new Mock<IOptionsMonitorCache<WorkItemSchedulerOptions>>();
        var controller = new WorkItemServerController(store, db.LoopRuns, server.Object, new ReadyClaimGate(), options.Object,
            Mock.Of<IWorkItemScheduler>(), new BootstrapCredentials("admin", null));

        var result = await controller.Put(new() { Url = New }, ct);

        Assert.Equal(accepted, result is OkObjectResult);
        Assert.Equal(accepted ? New : Old, (await store.GetByKeyAsync(AppSettingKeys.WorkItemServerUrl, ct))!.Value);
        options.Verify(o => o.TryRemove(Options.DefaultName), accepted ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task A_new_address_that_does_not_answer_hides_what_was_recorded_for_the_earlier_server()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestDb();
        var store = new AppSettingStore(db.Context);
        await store.UpsertAsync(AppSettingKeys.WorkItemServerUrl, Old, ct);
        await store.UpsertAsync(AppSettingKeys.WorkItemServerId, Guid.NewGuid().ToString(), ct);
        await db.LoopRuns.SetWorkItemStatusReasonAsync("166", "why");
        var controller = new WorkItemServerController(store, db.LoopRuns, Mock.Of<IWorkItemServerClient>(), new ReadyClaimGate(),
            Mock.Of<IOptionsMonitorCache<WorkItemSchedulerOptions>>(), Mock.Of<IWorkItemScheduler>(), new BootstrapCredentials("admin", null));

        await controller.Put(new() { Url = New }, ct);

        Assert.Null(await db.LoopRuns.GetWorkItemStatusReasonAsync("166"));
    }
}
