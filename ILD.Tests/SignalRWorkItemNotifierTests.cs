using ILD.Api.Configuration;
using ILD.Api.Hubs;
using ILD.Core.Services.Remote;
using Microsoft.AspNetCore.SignalR;
using Moq;

namespace ILD.Tests;

public class SignalRWorkItemNotifierTests
{
    private static (Mock<IHubContext<WorkItemHub>> ctx, Mock<IClientProxy> proxy) BuildHubContext()
    {
        var clients = new Mock<IHubClients>();
        var proxy = new Mock<IClientProxy>();
        clients.Setup(c => c.Group("work-items")).Returns(proxy.Object);
        var ctx = new Mock<IHubContext<WorkItemHub>>();
        ctx.SetupGet(c => c.Clients).Returns(clients.Object);
        return (ctx, proxy);
    }

    [Fact]
    public async Task WorkItemDeletedAsync_sends_the_deleted_id_and_affected_ids_to_the_work_item_group()
    {
        var (ctx, proxy) = BuildHubContext();
        object?[]? capturedArgs = null;
        proxy.Setup(p => p.SendCoreAsync("WorkItemDeleted", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((_, args, _) => capturedArgs = args)
            .Returns(Task.CompletedTask);

        await new SignalRWorkItemNotifier(ctx.Object).WorkItemDeletedAsync("a", new[] { "b", "c" });

        var payload = System.Text.Json.JsonSerializer.SerializeToElement(
            Assert.Single(capturedArgs!), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal("a", payload.GetProperty("workItemId").GetString());
        Assert.Equal(new[] { "b", "c" }, payload.GetProperty("affectedIds").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Theory]
    [InlineData(RemoteWorkItemStatus.Done, "Done")]
    [InlineData(RemoteWorkItemStatus.WaitingForIld, "WaitingForIld")]
    public async Task WorkItemStateChangedAsync_sends_each_status_by_its_name(RemoteWorkItemStatus status, string name)
    {
        var (ctx, proxy) = BuildHubContext();
        object?[]? capturedArgs = null;
        proxy.Setup(p => p.SendCoreAsync("WorkItemStateChanged", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((_, args, _) => capturedArgs = args)
            .Returns(Task.CompletedTask);

        await new SignalRWorkItemNotifier(ctx.Object).WorkItemStateChangedAsync("a", status, status);

        var payload = System.Text.Json.JsonSerializer.SerializeToElement(
            Assert.Single(capturedArgs!), new Microsoft.AspNetCore.SignalR.JsonHubProtocolOptions().PayloadSerializerOptions);
        Assert.Equal((name, name), (payload.GetProperty("oldStatus").GetString(), payload.GetProperty("newStatus").GetString()));
    }
}
