using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Data;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddDataLayer(this IServiceCollection services, Action<DbContextOptionsBuilder> configure)
    {
        services.AddDbContext<AppDbContext>(configure);
        services.AddDataStores();
        return services;
    }

    public static IServiceCollection AddDataStores(this IServiceCollection services)
    {
        services.AddScoped<ILoopRunStore, Stores.LoopRunStore>();
        services.AddScoped<ILoopTemplateStore, Stores.LoopTemplateStore>();
        services.AddScoped<IEventLogStore, Stores.EventLogStore>();
        services.AddScoped<IAuthStore, Stores.AuthStore>();
        services.AddScoped<IProviderStore, Stores.ProviderStore>();
        services.AddSingleton<Stores.AppSettingCache>();
        services.AddScoped<IAppSettingStore, Stores.AppSettingStore>();
        services.AddScoped<IUserPreferenceStore, Stores.UserPreferenceStore>();
        services.AddScoped<INetworkPolicyStore, Stores.NetworkPolicyStore>();
        services.AddScoped<INetworkForwardStore, Stores.NetworkForwardStore>();
        services.AddScoped<IPackageFeedStore, Stores.PackageFeedStore>();
        services.AddScoped<IGlobalVariableStore, Stores.GlobalVariableStore>();
        services.AddScoped<IGlobalVariableProposalStore, Stores.GlobalVariableProposalStore>();
        services.AddScoped<ILoopTemplateProposalStore, Stores.LoopTemplateProposalStore>();
        services.AddScoped<IHumanInputProposalStore, Stores.HumanInputProposalStore>();
        services.AddScoped<IIssueCommentProposalStore, Stores.IssueCommentProposalStore>();
        services.AddScoped<IWorkItemIssueLinkStore, Stores.WorkItemIssueLinkStore>();
        services.AddScoped<IAgentAttachmentStore, Stores.AgentAttachmentStore>();
        services.AddScoped<ICheckExecutionStore, Stores.CheckExecutionStore>();
        return services;
    }
}
