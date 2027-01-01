using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ILD.Tests;

internal static class TestHostServiceCollectionExtensions
{
    public static void RemoveHostedService<TService>(this IServiceCollection services)
        where TService : class, IHostedService
    {
        var descriptors = services
            .Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(TService))
            .ToList();

        foreach (var descriptor in descriptors)
        {
            services.Remove(descriptor);
        }
    }

    /// <summary>
    /// Leaves out a hosted service registered as <c>AddHostedService(sp => sp.GetRequiredService&lt;TService&gt;())</c>,
    /// which <see cref="RemoveHostedService{TService}"/> cannot recognise: its factory
    /// hands back a host that does nothing in its place, while the service itself stays resolvable.
    /// </summary>
    public static void RemoveForwardedHostedService<TService>(this IServiceCollection services)
        where TService : class, IHostedService
    {
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType != typeof(IHostedService) || descriptor.IsKeyedService) continue;
            if (descriptor.ImplementationFactory is not { } factory) continue;
            services[i] = new ServiceDescriptor(typeof(IHostedService), sp =>
            {
                var made = factory(sp);
                return made is TService ? new IdleHostedService() : made;
            }, descriptor.Lifetime);
        }
    }

    private sealed class IdleHostedService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public static void ReplaceSingleton<TService>(this IServiceCollection services, TService implementation)
        where TService : class
    {
        services.RemoveAll<TService>();
        services.AddSingleton(implementation);
    }

    public static void GuardExternalServices(this IServiceCollection services)
    {
        services.ReplaceSingleton<IProcessRunner>(new ThrowingProcessRunner());
        services.ReplaceSingleton<IWorktreePreviewService>(new ThrowingWorktreePreviewService());
        services.ReplaceSingleton<IRemoteProvider>(new ThrowingRemoteProvider());
        services.ReplaceSingleton<IAgentAdapterRegistry>(new ThrowingAgentAdapterRegistry());
    }

    private static InvalidOperationException Unexpected(string serviceName)
        => new($"Test host attempted to use {serviceName}. Override it explicitly in the test factory.");

    private sealed class ThrowingProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> args,
            string? workingDirectory = null,
            CancellationToken ct = default,
            IReadOnlyDictionary<string, string?>? environmentVariables = null,
            ProcessRunOptions? options = null)
            => throw Unexpected(nameof(IProcessRunner));
    }

    private sealed class ThrowingWorktreePreviewService : IWorktreePreviewService
    {
        public Task<IPreviewCopy> StartCopyAsync(PreviewCopyRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task EndCopyLeftBehindAsync(Guid runId, Guid executionId, string worktreePath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<WorktreePreviewResponse> GetStatusAsync(string worktreePath, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public Task<WorktreePreviewResponse> StartAsync(string worktreePath, WorktreePreviewStartOptions? options = null, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public Task<WorktreePreviewResponse> BeginStartAsync(string worktreePath, WorktreePreviewStartOptions? options = null, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public Task<WorktreePreviewResponse> StopAsync(string worktreePath, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public Task<WorktreePreviewResponse> StartServiceAsync(string worktreePath, string serviceName, WorktreePreviewStartOptions? options = null, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public Task<WorktreePreviewResponse> StopServiceAsync(string worktreePath, string serviceName, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public Task<string?> GetServiceConfigAsync(string worktreePath, string serviceName, string? profileName = null, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public Task UpdateServiceConfigAsync(string worktreePath, string serviceName, string serviceConfigJson, string? profileName = null, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public Task<string?> GetServiceLogAsync(string worktreePath, string serviceName, int maxBytes = 64 * 1024, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public Task<WorktreeInstallResult> InstallAsync(string worktreePath, string? profileName = null, string? customEnv = null, IReadOnlyList<PackageFeedCredential>? packageFeeds = null, PreviewVolumeScope? volumes = null, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public Task<WorktreePreviewValidationResult> ValidateConfigAsync(string worktreePath, string? profileName = null, CancellationToken cancellationToken = default)
            => throw Unexpected(nameof(IWorktreePreviewService));

        public bool IsPreviewRunning(string worktreePath)
            => false;

        public bool AnyPreviewRunning()
            => false;

        // Reached on every request to a *.{ILD_PREVIEW_PROXY_BASE} hostname, so it
        // reports "not running" rather than throwing — a test host that sets the
        // proxy base is exercising the proxy, not misusing the preview service.
        public Task<PreviewTarget> ResolvePreviewTargetAsync(string hostLabel, IWorkItemManager workItems, CancellationToken cancellationToken = default)
            => Task.FromResult(PreviewTarget.Failed(
                PreviewTargetOutcome.PreviewNotRunning,
                $"No preview runtime in the test host for '{hostLabel}'."));
    }

    private sealed class ThrowingRemoteProvider : IRemoteProvider
    {
        public Task<RemotePrResult> CreatePullRequestAsync(string repoUrl, string sourceBranch, string targetBranch, string title, string body)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<RemotePrResult?> FindOpenPullRequestAsync(string repoUrl, string sourceBranch)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<bool> MergePullRequestAsync(string repoUrl, string prNumber, string? expectedHeadSha = null)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<bool> DisablePullRequestAutoMergeAsync(string repoUrl, string prNumber)
            => throw Unexpected(nameof(IRemoteProvider));


        public Task<RemotePrStatus> GetPullRequestStatusAsync(string repoUrl, string prNumber)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<RemotePrSnapshot?> GetPullRequestSnapshotAsync(string repoUrl, string prNumber)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<RemoteCiLog> GetCheckLogAsync(string repoUrl, string checkId, int tailLines, int offset)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<RemoteCiLogSearch> SearchCheckLogAsync(string repoUrl, string checkId, System.Text.RegularExpressions.Regex pattern, int context)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<RemoteCiLog> GetCheckLogAroundAsync(string repoUrl, string checkId, int line, int lines)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<bool> DeleteBranchAsync(string repoUrl, string branchName)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<RemotePrWriteResult> CreatePullRequestCommentAsync(string repoUrl, string prNumber, string body)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<RemotePrWriteResult> PublishPullRequestArtifactAsync(
            string repoUrl, string prNumber, string? headSha, string name, string markdown, IReadOnlyList<PrArtifactImage> images)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<RemotePrReviewLedger> GetPullRequestReviewLedgerAsync(string repoUrl, string prNumber)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<RemotePrWriteResult> ReplyToReviewThreadAsync(string repoUrl, string prNumber, string commentId, string body)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<RemotePrWriteResult> ResolveReviewThreadAsync(string repoUrl, string prNumber, string threadId)
            => throw Unexpected(nameof(IRemoteProvider));

        public Task<bool> SupportsThreadResolutionAsync(string repoUrl)
            => throw Unexpected(nameof(IRemoteProvider));
    }

    private sealed class ThrowingAgentAdapterRegistry : IAgentAdapterRegistry
    {
        public Func<IAgentAdapter> ResolveForProvider(AiProvider provider)
            => throw Unexpected(nameof(IAgentAdapterRegistry));

        public string[] GetAllSupportedProviderTypes()
            => throw Unexpected(nameof(IAgentAdapterRegistry));

        public AdapterModelSupport GetModelSupport(string providerType)
            => throw Unexpected(nameof(IAgentAdapterRegistry));

        public AgentAdapterTraits GetTraits(string? providerType)
            => throw Unexpected(nameof(IAgentAdapterRegistry));
    }
}