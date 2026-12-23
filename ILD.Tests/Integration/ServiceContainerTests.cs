using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

/// <summary>
/// These services require every dependency a rule rests on, so a registration the app forgets
/// stops them from resolving. A service <see cref="ApiFactory"/> replaces with its own is not covered here.
/// </summary>
public class ServiceContainerTests
{
    [Fact]
    public void The_app_registers_everything_these_services_require()
    {
        using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;

        Assert.IsType<WorkItemManager>(services.GetRequiredService<IWorkItemManager>());
        Assert.IsType<ChatService>(services.GetRequiredService<IChatService>());
        Assert.IsType<ChatTitleGenerator>(services.GetRequiredService<ChatTitleGenerator>());
        Assert.IsType<AiUsageLeases>(services.GetRequiredService<IAiUsageLeases>());
    }
}
