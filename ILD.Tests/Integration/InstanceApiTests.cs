using System.Net;
using System.Net.Http.Json;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests.Integration;

public class InstanceApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_person_names_the_ild_and_a_blank_name_is_the_default_again()
    {
        using var factory = new ApiFactory();
        var client = await factory.CreateAuthenticatedClientAsync();

        Assert.Equal("Laptop", (await NameAsync(client, " Laptop ")).Name);
        Assert.Equal("Laptop", (await client.GetFromJsonAsync<InstanceController.InstanceResponse>("/api/v1/instance", Ct))!.Name);
        Assert.Equal("admin's ILD", (await NameAsync(client, "")).Name);

        var tooLong = await client.PutAsJsonAsync("/api/v1/instance", new { name = new string('x', InstanceIdentity.MaxNameLength + 1) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [Fact]
    public async Task A_name_from_the_environment_cannot_be_changed()
    {
        using var factory = new ApiFactory(extraConfiguration: new Dictionary<string, string?>
        {
            [InstanceIdentity.NameVariable] = "Gaming PC",
            ["ILD_PUBLIC_URL"] = "https://ild.example.com/",
        });
        var client = await factory.CreateAuthenticatedClientAsync();

        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync("/api/v1/instance", new { name = "Laptop" }, Ct)).StatusCode);
        var instance = await client.GetFromJsonAsync<InstanceController.InstanceResponse>("/api/v1/instance", Ct);
        Assert.Equal(("Gaming PC", true, "https://ild.example.com"), (instance!.Name, instance.NameFromEnvironment, instance.Url));
    }

    [Fact]
    public async Task The_scheduler_settings_say_when_the_server_is_too_old()
    {
        var notifier = new Mock<IWorkItemNotifier>();
        using var factory = new ApiFactory(configureServices: services =>
        {
            services.ReplaceSingleton(Mock.Of<IWorkItemServerClient>());
            services.ReplaceSingleton(notifier.Object);
        });
        var client = await factory.CreateAuthenticatedClientAsync();
        async Task<string?> ProblemAsync() => (await client.GetFromJsonAsync<Setting[]>("/api/v1/settings", Ct))!
            .SingleOrDefault(s => s.Key == "scheduler.problem")?.Value;
        Assert.Null(await ProblemAsync());

        var claims = factory.Services.GetRequiredService<IWorkItemClaims>();
        await claims.SettleAllAsync(new WorkItemServerOptions(), Ct);
        await claims.SettleAllAsync(new WorkItemServerOptions(), Ct);

        Assert.Equal(WorkItemClaims.ServerTooOld, await ProblemAsync());
        notifier.Verify(n => n.SchedulerStateChangedAsync(It.IsAny<bool>(), It.IsAny<int>()), Times.Once);
    }

    private sealed record Setting(string Key, string Value);

    private static async Task<InstanceController.InstanceResponse> NameAsync(HttpClient client, string name)
    {
        var response = await client.PutAsJsonAsync("/api/v1/instance", new { name }, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<InstanceController.InstanceResponse>(Ct))!;
    }
}
